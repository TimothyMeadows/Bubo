#include <audio2face/audio2face.h>
#include <audio2x/cuda_stream.h>
#include <audio2x/cuda_utils.h>

#include "stream_packets.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <exception>
#include <filesystem>
#include <fstream>
#include <iostream>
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

template <typename Type> Type read(std::istream& stream) {
    Type value{};
    require(static_cast<bool>(stream.read(reinterpret_cast<char*>(&value), sizeof(value))), "Truncated PCM packet");
    return value;
}

struct Audio {
    std::uint32_t rate{};
    std::vector<float> samples;
};

struct PcmHeader {
    std::uint32_t rate;
    std::uint32_t count;
};

PcmHeader read_pcm_header(std::istream& input) {
    std::array<char, 8> header{};
    require(static_cast<bool>(input.read(header.data(), header.size()))
        && std::string(header.data(), header.size()) == "BUBOPCM1", "Missing PCM packet");
    const auto rate = read<std::uint32_t>(input);
    const auto count = read<std::uint32_t>(input);
    require(rate >= 8000 && rate <= 96000 && count >= 1 && count <= rate * 100, "Unsupported PCM bounds");
    return {rate, count};
}

void read_pcm_samples(std::istream& input, std::span<float> samples) {
    for (auto& sample : samples) {
        sample = read<float>(input);
        require(std::isfinite(sample) && std::abs(sample) <= 1.0f, "Invalid normalized PCM");
    }
}

Audio read_audio(const std::filesystem::path& path) {
    std::ifstream input(path, std::ios::binary);
    const auto header = read_pcm_header(input);
    Audio audio {header.rate, std::vector<float>(header.count)};
    read_pcm_samples(input, audio.samples);
    require(input.peek() == std::char_traits<char>::eof(), "PCM packet has extra data");
    return audio;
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

struct Regression {
    Bundle bundle;
    std::uint32_t numerator;
    std::uint32_t denominator;
    std::vector<NamedWeight> names;
};

Regression open_regression(const char* model, std::uint32_t rate) {
    check(nva2x::SetCudaDeviceIfNeeded(0), "Select explicitly admitted CUDA device");
    using Option = nva2f::IGeometryExecutor::ExecutionOption;
    // The regression network runs on CUDA. The selected solver copies via the SDK
    // host result path, so the callback only handles owned host memory.
    Bundle bundle(nva2f::ReadRegressionBlendshapeSolveExecutorBundle(1, model, Option::SkinTongue, false, 60, 1, nullptr, nullptr));
    require(bundle != nullptr, "Unable to load selected regression model and blendshape solvers");
    auto& executor = bundle->GetExecutor();
    require(executor.GetResultType() == nva2f::IBlendshapeExecutor::ResultsType::HOST && executor.GetNbTracks() == 1
        && executor.GetSamplingRate() == rate, "Regression executor layout or input sample rate differs");
    std::size_t numerator = 0;
    std::size_t denominator = 0;
    executor.GetFrameRate(numerator, denominator);
    require(numerator >= 1 && numerator <= 240000 && denominator >= 1 && denominator <= 1001
        && numerator <= 240 * denominator, "Invalid executor frame fraction");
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

void write_results(const std::filesystem::path& path, const Audio& audio, std::uint32_t numerator,
    std::uint32_t denominator, const std::vector<NamedWeight>& names, const std::vector<Frame>& frames) {
    require(!std::filesystem::exists(path), "Result destination must be fresh");
    auto pending = path;
    pending += ".pending";
    require(!std::filesystem::exists(pending), "Interrupted output already exists");
    std::ofstream output(pending, std::ios::binary);
    output.exceptions(std::ios::failbit | std::ios::badbit);
    output.write("BUBOA2F1", 8);
    write(output, audio.rate);
    write(output, numerator);
    write(output, denominator);
    write(output, static_cast<std::uint32_t>(audio.samples.size()));
    write(output, static_cast<std::uint32_t>(names.size()));
    write(output, static_cast<std::uint32_t>(frames.size()));
    write_names(output, names);
    for (const auto& frame : frames) write_frame(output, frame);
    output.close();
    std::filesystem::rename(pending, path);
}

void run_offline(const char* model, const char* pcm, const char* result) {
    const auto audio = read_audio(pcm);
    Collector collector;
    std::vector<float> neutral;
    auto session = open_regression(model, audio.rate);
    auto& bundle = session.bundle;
    try {
        set_neutral(*bundle, neutral);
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
        write_results(result, audio, session.numerator, session.denominator, session.names, collector.frames);
    } catch (...) {
        retire_failed(bundle);
        throw;
    }
}

void run_stream(const char* model, const char* pcm, const char* result) {
    require(!std::filesystem::exists(std::filesystem::symlink_status(result)), "Streaming result directory must be fresh");
    std::ifstream input(pcm, std::ios::binary | std::ios::ate);
    const auto fileSize = input.tellg();
    require(static_cast<bool>(input.seekg(0)), "Cannot open complete PCM input");
    const auto header = read_pcm_header(input);
    require(fileSize == std::streampos(16 + static_cast<std::streamoff>(header.count) * static_cast<std::streamoff>(sizeof(float))),
        "PCM packet has an unmatched file length");

    Collector collector;
    std::vector<float> neutral;
    std::array<float, 512> inputBlock{};
    auto session = open_regression(model, header.rate);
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
        StreamPackets packets(result, header.rate, session.numerator, session.denominator, header.count, session.names);

        std::uint32_t acceptedSamples = 0;
        std::size_t dispatched = 0;
        const auto emit = [&] {
            const std::lock_guard<std::mutex> guard(collector.mutex);
            require(!collector.failed, "Invalid streaming blendshape callback");
            packets.emit(acceptedSamples, collector.frames);
            collector.frames.clear();
        };
        const auto drain_ready = [&] {
            while (nva2x::GetNbReadyTracks(executor) > 0) {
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
            // Accumulate accepts a host view asynchronously. Do not reuse the block early,
            // even when too little input is available to schedule an execution yet.
            check(cuda.Synchronize(), "Drain streaming CUDA input and results");
            emit();
        };

        while (acceptedSamples < header.count) {
            const auto count = std::min(header.count - acceptedSamples, static_cast<std::uint32_t>(inputBlock.size()));
            read_pcm_samples(input, std::span(inputBlock).first(count));
            check(audio.Accumulate(nva2x::HostTensorFloatConstView{inputBlock.data(), count}, cuda.Data()), "Accumulate streaming PCM");
            acceptedSamples += count;
            require(audio.NbAccumulatedSamples() == acceptedSamples, "Unexpected accumulated PCM count");
            drain_ready();

            // The SDK exposes the next input window's starting sample, which is also the
            // first sample that must be retained for the persistent solver's lookback.
            const auto keepFrom = std::min(executor.GetNextAudioSampleToRead(0), static_cast<std::size_t>(acceptedSamples));
            if (keepFrom > audio.NbDroppedSamples()) check(audio.DropSamplesBefore(keepFrom), "Retire consumed PCM buffers");
        }
        require(input.peek() == std::char_traits<char>::eof() && input.eof() && !input.bad(), "PCM packet has extra or unreadable data");
        check(audio.Close(), "Close streaming PCM input");
        const auto frameCount = executor.GetTotalNbFrames(0);
        require(frameCount > 0 && frameCount <= collector.limit && collector.received <= frameCount, "Invalid streaming frame budget");
        collector.limit = frameCount;
        drain_ready();
        require(!collector.failed && collector.received == frameCount, "Missing streaming blendshape callback results");
        bundle.reset();
        packets.complete(acceptedSamples, frameCount);
    } catch (...) {
        retire_failed(bundle);
        throw;
    }
}
}

int main(int argc, char** argv) {
    try {
        if (argc == 5 && std::string_view(argv[1]) == "--stream") run_stream(argv[2], argv[3], argv[4]);
        else {
            require(argc == 4, "Usage: bubo-audio2face MODEL_JSON PCM_PACKET RESULT_PACKET\n"
                "       bubo-audio2face --stream MODEL_JSON PCM_PACKET NEW_RESULT_DIRECTORY");
            run_offline(argv[1], argv[2], argv[3]);
        }
        return 0;
    } catch (const std::exception& error) {
        std::cerr << "Audio2Face worker failed: " << error.what() << '\n';
        return 1;
    }
}
