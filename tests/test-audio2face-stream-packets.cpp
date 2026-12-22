#include "../resources/model-to-performance/audio2face/stream_packets.h"

#include <array>
#include <exception>
#include <iostream>
#include <iterator>
#include <type_traits>

namespace {
using namespace bubo_audio2face;

template<typename Number> void append_le(std::string& bytes, Number number) {
    auto bits = static_cast<std::make_unsigned_t<Number>>(number);
    for (std::size_t index = 0; index < sizeof(Number); ++index) {
        bytes.push_back(static_cast<char>(bits & 255));
        bits >>= 8;
    }
}

void expect_packet(const std::filesystem::path& path, const std::string& expected) {
    std::ifstream input(path, std::ios::binary);
    require(static_cast<bool>(input), "Expected published packet");
    const std::string bytes {std::istreambuf_iterator<char>(input), std::istreambuf_iterator<char>()};
    require(bytes == expected, "Streaming packet bytes do not match the private protocol");
    auto pending = path;
    pending += ".pending";
    require(!std::filesystem::exists(pending), "Published packet left a pending alias");
}

template<typename Action> void reject(Action action) {
    try { action(); }
    catch (const std::exception&) { return; }
    throw std::runtime_error("Unexpectedly accepted invalid streaming operation");
}

std::string expected_batch(std::uint32_t sequence, std::uint32_t accepted, std::span<const Frame> frames) {
    std::string bytes = "BUBOAFB1";
    append_le(bytes, sequence);
    append_le(bytes, accepted);
    append_le(bytes, static_cast<std::uint32_t>(frames.size()));
    for (const auto& frame : frames) {
        append_le(bytes, frame.current);
        append_le(bytes, frame.next);
        append_le(bytes, 0x3f000000u); // 0.5
        append_le(bytes, 0xbe800000u); // -0.25
    }
    return bytes;
}

void test_packets(const std::filesystem::path& root) {
    constexpr std::uint32_t rate = 8000;
    constexpr std::uint32_t samples = 34447;
    const std::array names {NamedWeight{0, "mouth"}, NamedWeight{1, "tip\xc3\xa9"}};
    const auto stage = root / "stream";
    StreamPackets packets(stage, rate, 60, 1, samples, names);
    std::string open = "BUBOAFS1";
    for (const auto word : {rate, 60u, 1u, samples, 2u}) append_le(open, word);
    open.append("\0\5mouth\1\5tip\xc3\xa9", 14);
    expect_packet(stage / "open.bin", open);
    require(!std::filesystem::exists(stage / "complete.bin"), "Stream completed before input");
    reject([&] { StreamPackets duplicate(stage, rate, 60, 1, samples, names); });

    std::vector<Frame> frames;
    for (std::int64_t start = -133; start < samples; start += 133)
        frames.push_back({start, start + 133, {0.5f, -0.25f}});
    require(frames.size() == 260, "Test input length disagrees with the fixture");

    packets.emit(267, std::span(frames).first(3));
    expect_packet(stage / "frames-00000000.bin", expected_batch(0, 267, std::span(frames).first(3)));
    require(!std::filesystem::exists(stage / "complete.bin"), "Partial input published completion");
    reject([&] { packets.complete(267, 3); });
    reject([&] { packets.emit(266, std::span(frames).subspan(3, 1)); });
    reject([&] { packets.emit(400, std::span(frames).subspan(4, 1)); });
    reject([&] {
        const std::array invalid {Frame{266, 399, {std::numeric_limits<float>::quiet_NaN(), -0.25f}}};
        packets.emit(267, invalid);
    });
    require(!std::filesystem::exists(stage / "frames-00000001.bin"), "Invalid input published a callback batch");

    packets.emit(samples, std::span(frames).subspan(3));
    expect_packet(stage / "frames-00000001.bin", expected_batch(1, samples, std::span(frames).subspan(3, 256)));
    expect_packet(stage / "frames-00000002.bin", expected_batch(2, samples, std::span(frames).last(1)));
    reject([&] { packets.complete(samples, 259); });
    require(!std::filesystem::exists(stage / "complete.bin"), "Wrong frame count published completion");
    packets.complete(samples, 260);
    std::string complete = "BUBOAFC1";
    for (const auto word : {3u, 260u, samples}) append_le(complete, word);
    expect_packet(stage / "complete.bin", complete);
    reject([&] { packets.emit(samples, {}); });
    reject([&] { packets.complete(samples, 260); });

    std::vector<NamedWeight> wide;
    for (std::size_t index = 0; index < kMaxWeights; ++index)
        wide.push_back({0, "weight" + std::to_string(index)});
    StreamPackets bounded(root / "bounded", rate, 60, 1, samples, wide);
    const std::vector<Frame> oversized(1954);
    reject([&] { bounded.emit(samples, oversized); });
    require(!std::filesystem::exists(root / "bounded/frames-00000000.bin"), "The session value cap published an oversized batch");
}
}

int main(int argc, char** argv) {
    try {
        require(argc == 2, "Usage: audio2face-stream-packets-test NEW_OUTPUT_DIRECTORY");
        const std::filesystem::path root(argv[1]);
        require(std::filesystem::create_directory(root), "Test output must be fresh");
        test_packets(root);
        std::cout << "Audio2Face stream packet tests passed without an SDK or models.\n";
        return 0;
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
