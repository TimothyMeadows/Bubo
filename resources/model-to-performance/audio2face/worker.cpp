#include <audio2face/audio2face.h>
#include <audio2x/cuda_stream.h>
#include <audio2x/cuda_utils.h>

#include <array>
#include <bit>
#include <cmath>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <limits>
#include <memory>
#include <mutex>
#include <set>
#include <stdexcept>
#include <string>
#include <system_error>
#include <utility>
#include <vector>

namespace {
constexpr std::size_t kMaxFrames = 24004;
constexpr std::size_t kMaxWeights = 512;
constexpr std::size_t kMaxValues = 1000000;
static_assert(std::endian::native == std::endian::little && sizeof(float) == 4 && std::numeric_limits<float>::is_iec559);

void require(bool condition, const char* message) {
    if (!condition) throw std::runtime_error(message);
}

void check(std::error_code error, const char* action) {
    if (error) throw std::system_error(error, action);
}

template <typename Type> Type read(std::istream& stream) {
    Type value{};
    require(static_cast<bool>(stream.read(reinterpret_cast<char*>(&value), sizeof(value))), "Truncated PCM packet");
    return value;
}

template <typename Type> void write(std::ostream& stream, Type value) {
    stream.write(reinterpret_cast<const char*>(&value), sizeof(value));
}

struct Audio {
    std::uint32_t rate{};
    std::vector<float> samples;
};

Audio read_audio(const std::filesystem::path& path) {
    std::ifstream input(path, std::ios::binary);
    std::array<char, 8> header{};
    require(static_cast<bool>(input.read(header.data(), header.size()))
        && std::string(header.data(), header.size()) == "BUBOPCM1", "Missing PCM packet");
    const auto rate = read<std::uint32_t>(input);
    const auto count = read<std::uint32_t>(input);
    require(rate >= 8000 && rate <= 96000 && count >= 1 && count <= rate * 100, "Unsupported PCM bounds");
    Audio audio {rate, std::vector<float>(count)};
    for (auto& sample : audio.samples) {
        sample = read<float>(input);
        require(std::isfinite(sample) && std::abs(sample) <= 1.0f, "Invalid normalized PCM");
    }
    require(input.peek() == std::char_traits<char>::eof(), "PCM packet has extra data");
    return audio;
}

struct NamedWeight {
    std::uint8_t group{};
    std::string name;
};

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

struct Frame {
    std::int64_t current;
    std::int64_t next;
    std::vector<float> weights;
};

struct Collector {
    std::mutex mutex;
    std::size_t width{};
    std::size_t limit{};
    bool failed{};
    std::vector<Frame> frames;
};

void receive_frame(void* user, const nva2f::IBlendshapeExecutor::HostResults& value, std::error_code error) noexcept {
    auto& collector = *static_cast<Collector*>(user);
    const std::lock_guard<std::mutex> guard(collector.mutex);
    if (collector.failed) return;
    try {
        require(!error && value.trackIndex == 0 && value.weights.Size() == collector.width
            && value.weights.Data() != nullptr && collector.frames.size() < collector.limit
            && value.timeStampNextFrame > value.timeStampCurrentFrame
            && (collector.frames.empty() || collector.frames.back().current < value.timeStampCurrentFrame),
            "Invalid blendshape callback");
        Frame frame {value.timeStampCurrentFrame, value.timeStampNextFrame,
            {value.weights.Data(), value.weights.Data() + collector.width}};
        for (const auto weight : frame.weights)
            require(std::isfinite(weight) && std::abs(weight) <= 16.0f, "Nonfinite or unsupported solver weight");
        collector.frames.push_back(std::move(frame));
    } catch (...) {
        // An SDK-owned thread must never receive an exception or outlive this storage.
        collector.failed = true;
    }
}

struct Destroy {
    void operator()(nva2f::IBlendshapeExecutorBundle* value) const noexcept { if (value) value->Destroy(); }
};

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
    for (const auto& weight : names) {
        write(output, weight.group);
        write(output, static_cast<std::uint8_t>(weight.name.size()));
        output.write(weight.name.data(), weight.name.size());
    }
    for (const auto& frame : frames) {
        write(output, frame.current);
        write(output, frame.next);
        for (const auto weight : frame.weights) write(output, weight);
    }
    output.close();
    std::filesystem::rename(pending, path);
}
}

int main(int argc, char** argv) {
    try {
        require(argc == 4, "Usage: bubo-audio2face MODEL_JSON PCM_PACKET RESULT_PACKET");
        const auto audio = read_audio(argv[2]);
        check(nva2x::SetCudaDeviceIfNeeded(0), "Select explicitly admitted CUDA device");
        using Option = nva2f::IGeometryExecutor::ExecutionOption;
        // The regression network runs on CUDA. The selected solver copies via the SDK
        // host result path, so the callback only handles owned host memory.
        Collector collector;
        std::unique_ptr<nva2f::IBlendshapeExecutorBundle, Destroy> bundle(
            nva2f::ReadRegressionBlendshapeSolveExecutorBundle(1, argv[1], Option::SkinTongue, false, 60, 1, nullptr, nullptr));
        require(bundle != nullptr, "Unable to load selected regression model and blendshape solvers");
        auto& executor = bundle->GetExecutor();
        require(executor.GetResultType() == nva2f::IBlendshapeExecutor::ResultsType::HOST && executor.GetNbTracks() == 1
            && executor.GetSamplingRate() == audio.rate, "Regression executor layout or input sample rate differs");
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

        auto& emotion = bundle->GetEmotionAccumulator(0);
        const auto emotionCount = emotion.GetEmotionSize();
        require(emotionCount >= 1 && emotionCount <= kMaxWeights, "Unsupported neutral conditioning size");
        const std::vector<float> neutral(emotionCount, 0.0f);
        const auto cuda = bundle->GetCudaStream().Data();
        check(emotion.Accumulate(0, nva2x::HostTensorFloatConstView{neutral.data(), neutral.size()}, cuda), "Set neutral conditioning");
        check(emotion.Close(), "Close neutral conditioning");

        auto& audioAccumulator = bundle->GetAudioAccumulator(0);
        constexpr std::size_t inputBlock = 4096;
        for (std::size_t start = 0; start < audio.samples.size(); start += inputBlock) {
            auto count = audio.samples.size() - start;
            if (count > inputBlock) count = inputBlock;
            check(audioAccumulator.Accumulate(nva2x::HostTensorFloatConstView{audio.samples.data() + start, count}, cuda), "Accumulate PCM");
        }
        check(audioAccumulator.Close(), "Close PCM input");
        const auto frameCount = executor.GetTotalNbFrames(0);
        require(frameCount > 0 && frameCount <= kMaxFrames && frameCount * names.size() <= kMaxValues, "Invalid expected frame budget");
        collector.width = names.size();
        collector.limit = frameCount;
        collector.frames.reserve(frameCount);
        check(executor.SetResultsCallback(receive_frame, &collector), "Register blendshape callback");
        try {
            std::size_t dispatched = 0;
            while (nva2x::GetNbReadyTracks(executor) > 0) {
                require(dispatched++ < frameCount, "Executor did not drain");
                std::size_t tracks = 0;
                check(executor.Execute(&tracks), "Execute regression model");
                require(tracks == 1, "Unexpected executed track count");
            }
            check(executor.Wait(0), "Drain host callbacks");
            check(bundle->GetCudaStream().Synchronize(), "Drain CUDA stream");
            require(!collector.failed && collector.frames.size() == frameCount, "Missing or invalid blendshape callback results");
        } catch (...) {
            const auto ignored = executor.Wait(0);
            (void)ignored;
            bundle.reset(); // Retire SDK owners while callback and source memory still exist.
            throw;
        }
        write_results(argv[3], audio, static_cast<std::uint32_t>(numerator), static_cast<std::uint32_t>(denominator), names, collector.frames);
        return 0;
    } catch (const std::exception& error) {
        std::cerr << "Audio2Face worker failed: " << error.what() << '\n';
        return 1;
    }
}
