#include <audio2face/audio2face.h>
#include <audio2emotion/audio2emotion.h>
#include <audio2x/cuda_stream.h>
#include <audio2x/cuda_utils.h>

#include "pcm_packet.h"
#include "linux_crypto_identity.h"
#include "stop_control.h"

#include <algorithm>
#include <array>
#include <charconv>
#include <cmath>
#include <cstdint>
#include <exception>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <limits>
#include <memory>
#include <mutex>
#include <set>
#include <span>
#include <string>
#include <string_view>
#include <system_error>
#include <utility>
#include <vector>

namespace {
using namespace bubo_audio2face;

void check(std::error_code error, const char* action) {
    if (error) throw std::system_error(error, action);
}

PcmAudio read_audio(const std::filesystem::path& path, std::optional<std::string_view> expected) {
    std::ifstream input(path, std::ios::binary);
    return read_pcm(input, expected);
}

void collect_names(std::vector<NamedWeight>& names, nva2f::IBlendshapeSolver* solver, std::uint8_t group) {
    require(solver != nullptr, "Selected blendshape solver is missing");
    const auto count = solver->NumBlendshapePoses();
    require(count > 0 && names.size() + static_cast<std::size_t>(count) <= kMaxWeights, "Invalid solver layout");
    std::set<std::string> seen;
    for (int index = 0; index < count; ++index) {
        const auto raw = solver->GetPoseName(index);
        require(raw != nullptr, "Missing pose name");
        const std::string name(raw);
        require(!name.empty() && name.size() <= 128 && seen.insert(name).second, "Ambiguous pose name");
        names.push_back({group, name});
    }
}

struct Collector {
    std::mutex mutex;
    std::size_t width{};
    std::size_t limit{};
    std::size_t received{};
    std::int64_t lastCurrent{};
    bool failed{};
    std::vector<Frame> frames;
};

void receive_frame(void* user, const nva2f::IBlendshapeExecutor::HostResults& value, std::error_code error) noexcept {
    auto& collector = *static_cast<Collector*>(user);
    const std::lock_guard<std::mutex> guard(collector.mutex);
    if (collector.failed) return;
    try {
        require(!error && value.trackIndex == 0 && value.weights.Size() == collector.width
            && value.weights.Data() != nullptr && collector.received < collector.limit
            && value.timeStampNextFrame > value.timeStampCurrentFrame
            && (collector.received == 0 || collector.lastCurrent < value.timeStampCurrentFrame),
            "Invalid blendshape callback");
        Frame frame {value.timeStampCurrentFrame, value.timeStampNextFrame,
            {value.weights.Data(), value.weights.Data() + collector.width}};
        for (const auto weight : frame.weights)
            require(std::isfinite(weight) && std::abs(weight) <= 16.0f, "Nonfinite or unsupported solver weight");
        collector.frames.push_back(std::move(frame));
        collector.lastCurrent = value.timeStampCurrentFrame;
        ++collector.received;
    } catch (...) {
        // An SDK-owned thread must never receive an exception or outlive this storage.
        collector.failed = true;
    }
}

struct Destroy {
    void operator()(nva2f::IBlendshapeExecutorBundle* value) const noexcept { if (value) value->Destroy(); }
};

using Bundle = std::unique_ptr<nva2f::IBlendshapeExecutorBundle, Destroy>;

struct SpeechExecutor {
    Bundle bundle;
    std::uint32_t numerator;
    std::uint32_t denominator;
    std::vector<NamedWeight> names;
};

struct DiffusionProfile {
    std::size_t identity;
    std::uint32_t numerator;
    std::uint32_t denominator;
};

std::uint32_t bounded_argument(std::string_view text, std::uint32_t minimum, std::uint32_t maximum) {
    std::uint32_t value = 0;
    const auto [end, error] = std::from_chars(text.data(), text.data() + text.size(), value);
    require(error == std::errc{} && end == text.data() + text.size() && value >= minimum && value <= maximum,
        "Unsupported diffusion identity or frame cadence argument");
    return value;
}

SpeechExecutor open_executor(const char* model, std::uint32_t rate, std::optional<DiffusionProfile> diffusion = std::nullopt) {
    check(nva2x::SetCudaDeviceIfNeeded(0), "Select explicitly admitted CUDA device");
    using Option = nva2f::IGeometryExecutor::ExecutionOption;
    // The network runs on CUDA. The selected solver copies via the SDK
    // host result path, so the callback only handles owned host memory.
    Bundle bundle(diffusion
        ? nva2f::ReadDiffusionBlendshapeSolveExecutorBundle(1, model, Option::SkinTongue, false, diffusion->identity, true, nullptr, nullptr)
        : nva2f::ReadRegressionBlendshapeSolveExecutorBundle(1, model, Option::SkinTongue, false, 60, 1, nullptr, nullptr));
    require(bundle != nullptr, "Unable to load selected model and blendshape solvers");
    auto& executor = bundle->GetExecutor();
    require(executor.GetResultType() == nva2f::IBlendshapeExecutor::ResultsType::HOST && executor.GetNbTracks() == 1
        && executor.GetSamplingRate() == rate, "Audio2Face executor layout or input sample rate differs");
    std::size_t numerator = 0;
    std::size_t denominator = 0;
    executor.GetFrameRate(numerator, denominator);
    require(numerator >= 1 && numerator <= 240000 && denominator >= 1 && denominator <= 1001
        && numerator <= 240 * denominator, "Invalid executor frame fraction");
    const auto expectedNumerator = diffusion ? diffusion->numerator : 60;
    const auto expectedDenominator = diffusion ? diffusion->denominator : 1;
    require(numerator * expectedDenominator == denominator * expectedNumerator, "Audio2Face executor cadence differs from the installed profile");
    std::vector<NamedWeight> names;
    nva2f::IBlendshapeSolver* skin = nullptr;
    nva2f::IBlendshapeSolver* tongue = nullptr;
    check(nva2f::GetExecutorSkinSolver(executor, 0, &skin), "Read skin solver");
    check(nva2f::GetExecutorTongueSolver(executor, 0, &tongue), "Read tongue solver");
    collect_names(names, skin, 0);
    collect_names(names, tongue, 1);
    require(names.size() == executor.GetWeightCount(), "Actual solver weights do not match named layout");
    return {std::move(bundle), static_cast<std::uint32_t>(numerator), static_cast<std::uint32_t>(denominator), std::move(names)};
}

void set_neutral(nva2f::IBlendshapeExecutorBundle& bundle, std::vector<float>& storage) {
    auto& emotion = bundle.GetEmotionAccumulator(0);
    const auto count = emotion.GetEmotionSize();
    require(count >= 1 && count <= kMaxWeights, "Unsupported neutral conditioning size");
    storage.assign(count, 0.0f);
    check(emotion.Accumulate(0, nva2x::HostTensorFloatConstView{storage.data(), storage.size()},
        bundle.GetCudaStream().Data()), "Set neutral conditioning");
    check(emotion.Close(), "Close neutral conditioning");
}

struct DestroyConditioningObject {
    template<typename T> void operator()(T* value) const noexcept { if (value) value->Destroy(); }
};

struct ConditioningSink {
    nva2x::IEmotionAccumulator& target;
    std::size_t width;
    cudaStream_t stream;
    std::size_t count{};
    std::int64_t last = std::numeric_limits<std::int64_t>::min();
    bool failed{};
};

bool condition_face(void* user, const nva2e::IEmotionExecutor::Results& frame) noexcept {
    auto& sink = *static_cast<ConditioningSink*>(user);
    if (sink.failed || frame.trackIndex != 0 || frame.emotions.Size() != sink.width || !frame.emotions.Data() || frame.cudaStream != sink.stream
        || frame.timeStampCurrentFrame <= sink.last || frame.timeStampNextFrame <= frame.timeStampCurrentFrame
        || sink.count >= kMaxFrames) {
        sink.failed = true;
        return false;
    }
    // The pinned executor calls synchronously from Execute. Pass its borrowed
    // device view directly to the face accumulator on the same CUDA stream.
    sink.failed = bool(sink.target.Accumulate(frame.timeStampCurrentFrame, frame.emotions, frame.cudaStream));
    if (sink.failed) return false;
    sink.last = frame.timeStampCurrentFrame;
    ++sink.count;
    return true;
}

void set_internal_conditioning(nva2f::IBlendshapeExecutorBundle& bundle, const char* model, std::uint32_t rate) {
    using Model = nva2e::IClassifierModel::IEmotionModelInfo;
    using Executor = nva2e::IEmotionExecutor;
    std::unique_ptr<Model, DestroyConditioningObject> info(nva2e::ReadClassifierModelInfo(model));
    require(info != nullptr, "Unable to load the selected internal conditioning model");

    const nva2x::IAudioAccumulator* audio = &bundle.GetAudioAccumulator(0);
    auto& target = bundle.GetEmotionAccumulator(0);
    auto& stream = bundle.GetCudaStream();
    ConditioningSink sink{target, target.GetEmotionSize(), stream.Data()};
    require(sink.width >= 1 && sink.width <= kMaxWeights, "Unsupported internal conditioning layout");
    const nva2e::EmotionExecutorCreationParameters parameters{stream.Data(), 1, &audio};
    // The upstream offline benchmark uses this classifier window and 30 Hz.
    const auto classifier = info->GetExecutorCreationParameters(60000, 30, 1, 0);
    std::unique_ptr<Executor, DestroyConditioningObject> executor(nva2e::CreateClassifierEmotionExecutor(parameters, classifier));
    require(executor && executor->GetNbTracks() == 1 && executor->GetSamplingRate() == rate
        && executor->GetEmotionsSize() == sink.width, "Internal conditioning clock or output layout differs");
    try {
        check(executor->SetResultsCallback(condition_face, &sink), "Bind internal face conditioning");
        std::size_t executions = 0;
        while (nva2x::GetNbReadyTracks(*executor) > 0) {
            require(executions++ < kMaxFrames, "Internal face conditioning did not drain");
            std::size_t tracks = 0;
            check(executor->Execute(&tracks), "Run internal face conditioning");
            require(tracks == 1 && !sink.failed, "Invalid internal conditioning callback");
        }
        check(stream.Synchronize(), "Drain internal conditioning stream");
        require(sink.count != 0 && !target.IsEmpty(), "Internal conditioning produced no face inputs");
        check(target.Close(), "Close internal conditioning input");
    } catch (...) {
        (void)stream.Synchronize();
        throw;
    }
}

void execute_one(nva2f::IBlendshapeExecutor& executor, std::size_t& dispatched, std::size_t limit) {
    require(dispatched++ < limit, "Executor did not drain");
    std::size_t tracks = 0;
    check(executor.Execute(&tracks), "Execute regression model");
    require(tracks == 1, "Unexpected executed track count");
}

void retire_failed(Bundle& bundle) {
    if (!bundle) return;
    (void)bundle->GetExecutor().Wait(0);
    (void)bundle->GetCudaStream().Synchronize();
    bundle.reset(); // Retire SDK owners while callback and source memory still exist.
}

void run_offline(const char* model, const char* pcm, const char* result, std::optional<std::string_view> expected,
    std::optional<DiffusionProfile> diffusion, const char* conditioningModel) {
    const auto audio = read_audio(pcm, expected);
    Collector collector;
    std::vector<float> neutral;
    auto session = open_executor(model, audio.rate, diffusion);
    auto& bundle = session.bundle;
    try {
        if (!conditioningModel) set_neutral(*bundle, neutral);
        auto& executor = bundle->GetExecutor();
        const auto cuda = bundle->GetCudaStream().Data();
        auto& audioAccumulator = bundle->GetAudioAccumulator(0);
        constexpr std::size_t inputBlock = 4096;
        for (std::size_t start = 0; start < audio.samples.size(); start += inputBlock) {
            auto count = audio.samples.size() - start;
            if (count > inputBlock) count = inputBlock;
            check(audioAccumulator.Accumulate(nva2x::HostTensorFloatConstView{audio.samples.data() + start, count}, cuda), "Accumulate PCM");
        }
        check(audioAccumulator.Close(), "Close PCM input");
        if (conditioningModel) set_internal_conditioning(*bundle, conditioningModel, audio.rate);
        const auto frameCount = executor.GetTotalNbFrames(0);
        require(frameCount > 0 && frameCount <= kMaxFrames && frameCount * session.names.size() <= kMaxValues, "Invalid expected frame budget");
        collector.width = session.names.size();
        collector.limit = frameCount;
        collector.frames.reserve(frameCount);
        check(executor.SetResultsCallback(receive_frame, &collector), "Register blendshape callback");
        std::size_t dispatched = 0;
        while (nva2x::GetNbReadyTracks(executor) > 0) {
            execute_one(executor, dispatched, frameCount);
        }
        check(executor.Wait(0), "Drain host callbacks");
        check(bundle->GetCudaStream().Synchronize(), "Drain CUDA stream");
        require(!collector.failed && collector.frames.size() == frameCount, "Missing or invalid blendshape callback results");
        write_offline_packet(result, audio.rate, static_cast<std::uint32_t>(audio.samples.size()),
            session.numerator, session.denominator, session.names, collector.frames);
    } catch (...) {
        retire_failed(bundle);
        throw;
    }
}

int run_stream(const char* model, const char* pcm, const char* result, std::optional<std::string_view> expected) {
    require(!std::filesystem::exists(std::filesystem::symlink_status(result)), "Streaming result directory must be fresh");
    StreamStopControl stop;
    const auto input = read_audio(pcm, expected);
    const auto inputCount = static_cast<std::uint32_t>(input.samples.size());

    Collector collector;
    std::vector<float> neutral;
    constexpr std::uint32_t inputBlock = 512;
    auto session = open_executor(model, input.rate);
    auto& bundle = session.bundle;
    try {
        auto& executor = bundle->GetExecutor();
        auto& audio = bundle->GetAudioAccumulator(0);
        auto& cuda = bundle->GetCudaStream();
        collector.width = session.names.size();
        collector.limit = std::min(kMaxFrames, kMaxValues / collector.width);
        collector.frames.reserve(kMaxBatchFrames);
        set_neutral(*bundle, neutral);
        check(executor.SetResultsCallback(receive_frame, &collector), "Register blendshape callback");
        StreamPackets packets(result, input.rate, session.numerator, session.denominator, inputCount, session.names);

        std::uint32_t acceptedSamples = 0;
        std::size_t dispatched = 0;
        const auto stop_if_requested = [&] {
            const auto requested = stop.poll();
            if (!requested) return false;
            check(executor.Wait(0), "Drain host callbacks for cooperative stop");
            check(cuda.Synchronize(), "Drain CUDA for cooperative stop");
            bundle.reset();
            {
                const std::lock_guard<std::mutex> guard(collector.mutex);
                require(!collector.failed && collector.received == dispatched, "Invalid callback retirement for cooperative stop");
            }
            std::cout << "stopped " << *requested << '\n' << std::flush;
            require(static_cast<bool>(std::cout), "Unable to acknowledge Audio2Face stop");
            return true;
        };
        const auto emit = [&] {
            const std::lock_guard<std::mutex> guard(collector.mutex);
            require(!collector.failed, "Invalid streaming blendshape callback");
            packets.emit(acceptedSamples, collector.frames);
            collector.frames.clear();
        };
        const auto drain_ready = [&] {
            while (nva2x::GetNbReadyTracks(executor) > 0) {
                if (stop_if_requested()) return true;
                execute_one(executor, dispatched, collector.limit);
                // Regression schedules one ordered result per execution. Complete the SDK-owned
                // host callback before executing another frame or publishing a batch.
                check(executor.Wait(0), "Drain streaming host callback");
                {
                    const std::lock_guard<std::mutex> guard(collector.mutex);
                    require(!collector.failed && collector.received == dispatched, "Missing or duplicate streaming callback");
                }
                if (dispatched % kMaxBatchFrames == 0) emit();
            }
            // Finish the CUDA intake even if this block alone did not make a frame ready.
            check(cuda.Synchronize(), "Drain streaming CUDA input and results");
            if (stop_if_requested()) return true;
            emit();
            return false;
        };

        while (acceptedSamples < inputCount) {
            if (stop_if_requested()) return cooperative_stop_exit;
            const auto count = std::min(inputCount - acceptedSamples, inputBlock);
            check(audio.Accumulate(nva2x::HostTensorFloatConstView{input.samples.data() + acceptedSamples, count}, cuda.Data()), "Accumulate streaming PCM");
            acceptedSamples += count;
            require(audio.NbAccumulatedSamples() == acceptedSamples, "Unexpected accumulated PCM count");
            if (drain_ready()) return cooperative_stop_exit;

            // The SDK exposes the next input window's starting sample, which is also the
            // first sample that must be retained for the persistent solver's lookback.
            const auto keepFrom = std::min(executor.GetNextAudioSampleToRead(0), static_cast<std::size_t>(acceptedSamples));
            if (keepFrom > audio.NbDroppedSamples()) check(audio.DropSamplesBefore(keepFrom), "Retire consumed PCM buffers");
        }
        if (stop_if_requested()) return cooperative_stop_exit;
        check(audio.Close(), "Close streaming PCM input");
        const auto frameCount = executor.GetTotalNbFrames(0);
        require(frameCount > 0 && frameCount <= collector.limit && collector.received <= frameCount, "Invalid streaming frame budget");
        collector.limit = frameCount;
        if (drain_ready() || stop_if_requested()) return cooperative_stop_exit;
        stop.require_no_partial();
        require(!collector.failed && collector.received == frameCount, "Missing streaming blendshape callback results");
        bundle.reset();
        packets.complete(acceptedSamples, frameCount);
        return 0;
    } catch (...) {
        retire_failed(bundle);
        throw;
    }
}
}

int main(int argc, char** argv) {
    try {
        const bool streaming = argc > 1 && std::string_view(argv[1]) == "--stream";
        const bool diffusion = argc > 1 && std::string_view(argv[1]) == "--diffusion";
        std::optional<DiffusionProfile> profile;
        if (diffusion) {
            require(argc > 4, "Diffusion requires an explicitly selected identity and cadence");
            profile = DiffusionProfile{bounded_argument(argv[2], 0, 2), bounded_argument(argv[3], 1, 240000),
                bounded_argument(argv[4], 1, 1001)};
            require(profile->numerator >= profile->denominator && profile->numerator <= 60 * profile->denominator,
                "Diffusion cadence is outside the supported frame rate");
        }
        const int firstPath = streaming ? 2 : diffusion ? 5 : 1;
        const int required = firstPath + 3;
        const bool conditioned = !streaming && argc == required + 4 && std::string_view(argv[required + 2]) == "--internal-audio2emotion-v2.2";
        const bool hasDigest = (argc == required + 2 || conditioned) && std::string_view(argv[required]) == "--pcm-sha256";
        require(hasDigest || (!streaming && !diffusion && argc == required),
            "Usage: bubo-audio2face MODEL_JSON PCM_PACKET RESULT_PACKET [--pcm-sha256 SHA256]\n"
            "       bubo-audio2face --diffusion IDENTITY_INDEX FPS_NUMERATOR FPS_DENOMINATOR MODEL_JSON PCM_PACKET RESULT_PACKET --pcm-sha256 SHA256\n"
            "       offline with explicit PCM digest may add --internal-audio2emotion-v2.2 MODEL_JSON\n"
            "       bubo-audio2face --stream MODEL_JSON PCM_PACKET NEW_RESULT_DIRECTORY --pcm-sha256 SHA256");
#ifdef __linux__
        require_linux_crypto_mapping(std::array{
            reinterpret_cast<std::uintptr_t>(&OPENSSL_init_crypto),
            reinterpret_cast<std::uintptr_t>(&EVP_MD_CTX_new),
            reinterpret_cast<std::uintptr_t>(&EVP_MD_CTX_free),
            reinterpret_cast<std::uintptr_t>(&EVP_sha256),
            reinterpret_cast<std::uintptr_t>(&EVP_DigestInit_ex),
            reinterpret_cast<std::uintptr_t>(&EVP_DigestUpdate),
            reinterpret_cast<std::uintptr_t>(&EVP_DigestFinal_ex),
        }, streaming || std::getenv("BUBO_AUDIO2FACE_PCM_SHA256") != nullptr);
#endif
        const auto explicitDigest = hasDigest ? std::optional<std::string_view>(argv[required + 1]) : std::nullopt;
        const auto expected = streaming ? explicitDigest : offline_pcm_digest(explicitDigest);
        if (streaming) return run_stream(argv[firstPath], argv[firstPath + 1], argv[firstPath + 2], expected);
        run_offline(argv[firstPath], argv[firstPath + 1], argv[firstPath + 2], expected, profile,
            conditioned ? argv[required + 3] : nullptr);
        return 0;
    } catch (const std::exception& error) {
        std::cerr << "Audio2Face worker failed: " << error.what() << '\n';
        return 1;
    }
}
