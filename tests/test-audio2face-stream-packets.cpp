#include "../resources/model-to-performance/audio2face/stream_packets.h"
#include "../resources/model-to-performance/audio2face/stop_control.h"

#include <array>
#include <exception>
#include <fstream>
#include <iostream>
#include <iterator>
#include <string_view>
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

void expect_bytes(const std::filesystem::path& path, const std::string& expected) {
    std::ifstream input(path, std::ios::binary);
    require(static_cast<bool>(input), "Expected published packet");
    const std::string bytes {std::istreambuf_iterator<char>(input), std::istreambuf_iterator<char>()};
    require(bytes == expected, "Audio2Face packet bytes do not match the private protocol");
}

void expect_packet(const std::filesystem::path& path, const std::string& expected) {
    expect_bytes(path, expected);
    auto pending = path;
    pending += ".pending";
    require(!std::filesystem::exists(pending), "Published packet left a pending alias");
}

template<typename Action> void reject(Action action, std::string_view expected = {}) {
    try { action(); }
    catch (const std::exception& error) {
        if (!std::string_view(error.what()).starts_with(expected)) throw;
        return;
    }
    throw std::runtime_error("Unexpectedly accepted invalid streaming operation");
}

class ControlPipe {
public:
    ControlPipe() {
#ifdef _WIN32
        require(::CreatePipe(&reader, &writer_, nullptr, 0), "Create stop fixture pipe");
#else
        int handles[2];
        require(::pipe(handles) == 0, "Create stop fixture pipe");
        reader = handles[0];
        writer_ = handles[1];
#endif
    }

    ControlPipe(const ControlPipe&) = delete;
    ControlPipe& operator=(const ControlPipe&) = delete;
    ~ControlPipe() { close(writer_); close(reader); }

    void send(std::string_view bytes) const {
#ifdef _WIN32
        DWORD written = 0;
        require(::WriteFile(writer_, bytes.data(), static_cast<DWORD>(bytes.size()), &written, nullptr)
            && written == bytes.size(), "Write stop fixture bytes");
#else
        require(::write(writer_, bytes.data(), bytes.size()) == static_cast<ssize_t>(bytes.size()), "Write stop fixture bytes");
#endif
    }

    void finish() { close(writer_); }

    StreamStopControl::Pipe reader;

private:
    StreamStopControl::Pipe writer_;

    static void close(StreamStopControl::Pipe& handle) {
#ifdef _WIN32
        if (handle != nullptr) ::CloseHandle(handle);
        handle = nullptr;
#else
        if (handle != -1) ::close(handle);
        handle = -1;
#endif
    }
};

void test_stop_control() {
    const std::string job = "01ab23456789cdef01ab23456789cdef";
    const std::string challenge = "abc123de456f7890abc123de456f7890";
    const auto identity = job + ' ' + challenge;
    const auto command = "stop " + identity + '\n';
    {
        ControlPipe pipe;
        StreamStopControl control(pipe.reader);
        require(!control.poll(), "An empty open pipe is not a stop");
        pipe.send(std::string_view(command).substr(0, 3));
        require(!control.poll(), "A command prefix is not a stop");
        pipe.send(std::string_view(command).substr(3, command.size() - 4));
        require(!control.poll(), "A command without its newline is not a stop");
        pipe.send("\n");
        require(control.poll() == identity, "A split command must return the exact guardian job and challenge");
    }
    {
        ControlPipe pipe;
        StreamStopControl control(pipe.reader);
        pipe.finish();
        require(!control.poll() && !control.poll(), "Legacy EOF alone is not a stop");
        control.require_no_partial();
    }
    {
        ControlPipe pipe;
        StreamStopControl control(pipe.reader);
        pipe.send(command);
        pipe.finish();
        require(control.poll() == identity, "A complete command stays valid when its sender closes the pipe");
    }
    {
        ControlPipe pipe;
        StreamStopControl control(pipe.reader);
        pipe.send("stop 01");
        require(!control.poll(), "A truncated job id is not a stop");
        reject([&] { control.require_no_partial(); }, "Incomplete Audio2Face stop command");
        pipe.finish();
        reject([&] { control.poll(); }, "Incomplete Audio2Face stop command");
    }
    for (const auto& malformed : {"STOP " + identity + '\n', "stop A" + identity.substr(1) + '\n',
            "stop " + identity + "\r\n", "stop " + identity.substr(1) + '\n', "stop " + job + '\n',
            "stop " + job + ' ' + challenge.substr(1) + '\n', "stop " + job + " A" + challenge.substr(1) + '\n',
            "stop " + job + ':' + challenge + '\n', command + "x", command + command}) {
        ControlPipe pipe;
        StreamStopControl control(pipe.reader);
        pipe.send(malformed);
        reject([&] { control.poll(); }, "Malformed Audio2Face stop command");
    }
}

void write_fixture_bytes(const std::filesystem::path& file, const std::string& bytes) {
    std::ofstream output(file, std::ios::binary);
    output.exceptions(std::ios::failbit | std::ios::badbit);
    output.write(bytes.data(), bytes.size());
    output.close();
}

void test_publish_collisions(const std::filesystem::path& root) {
    const auto path = root / "collision.bin";
    const auto pending = root / "collision.bin.pending";
    reject([&] {
        stream_packet_files::publish(path, [&](std::ostream& output) {
            require(std::filesystem::is_regular_file(pending) && !std::filesystem::exists(path),
                "Collision must happen after exclusive pending creation and before the final name exists");
            write_fixture_bytes(path, "competing closed packet");
            output << "late work";
        });
    }, "Unable to publish closed Audio2Face packet without replacement");
    expect_bytes(path, "competing closed packet");
    expect_bytes(pending, "late work");

    const auto second = root / "already-pending.bin";
    const auto secondPending = root / "already-pending.bin.pending";
    write_fixture_bytes(secondPending, "other writer's pending packet");
    bool encoded = false;
    reject([&] {
        stream_packet_files::publish(second, [&](std::ostream&) { encoded = true; });
    }, "Unable to exclusively create pending Audio2Face packet");
    require(!encoded && !std::filesystem::exists(second), "A pending collision must stop before encoding");
    expect_bytes(secondPending, "other writer's pending packet");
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

void test_offline_packet(const std::filesystem::path& root) {
    constexpr std::uint32_t rate = 8000, samples = 400;
    const std::array names {NamedWeight{0, "mouth"}, NamedWeight{1, "tip\xc3\xa9"}};
    const std::array frames {Frame{-133, 0, {.5f, -.25f}}, Frame{0, 133, {.5f, -.25f}},
        Frame{133, 266, {.5f, -.25f}}, Frame{266, 400, {.5f, -.25f}}};
    std::string expected = "BUBOA2F1";
    for (const auto word : {rate, 60u, 1u, samples, 2u, 4u}) append_le(expected, word);
    expected.append("\0\5mouth\1\5tip\xc3\xa9", 14);
    constexpr std::size_t batchHeader = 20;
    expected.append(expected_batch(0, samples, frames).substr(batchHeader));
    const auto run = [&](const std::filesystem::path& path) {
        write_offline_packet(path, rate, samples, 60, 1, names, frames);
    };

    const auto regular = root / "offline.bin";
    run(regular);
    expect_packet(regular, expected);

    const auto foreignFinal = root / "offline-existing-final.bin";
    const auto retained = root / "offline-existing-final.bin.pending";
    write_fixture_bytes(foreignFinal, "another writer's final offline packet");
    reject([&] { run(foreignFinal); }, "Unable to publish closed Audio2Face packet without replacement");
    expect_bytes(foreignFinal, "another writer's final offline packet");
    expect_bytes(retained, expected);

    const auto absentFinal = root / "offline-existing-pending.bin";
    const auto foreignPending = root / "offline-existing-pending.bin.pending";
    write_fixture_bytes(foreignPending, "another writer's pending offline packet");
    reject([&] { run(absentFinal); }, "Unable to exclusively create pending Audio2Face packet");
    require(!std::filesystem::exists(absentFinal), "An offline pending collision published a final packet");
    expect_bytes(foreignPending, "another writer's pending offline packet");
}

void test_zero_coverage(const std::filesystem::path& root) {
    constexpr std::uint32_t rate = 96000, interval = rate / 60, samples = 2 * interval;
    const std::array names {NamedWeight{0, "mouth"}, NamedWeight{1, "tongue"}};
    for (const std::int64_t start : {1, static_cast<int>(interval)}) {
        const auto stage = root / ("late-start-" + std::to_string(start));
        StreamPackets packets(stage, rate, 60, 1, samples, names);
        const std::array frames {Frame{start, interval + start, {.5f, -.25f}},
            Frame{interval + start, samples + start, {.5f, -.25f}}};
        reject([&] { packets.emit(samples, frames); }, "Invalid streaming callback timing or width");
        reject([&] { packets.complete(samples, frames.size()); }, "Incomplete streaming callback results");
        require(!std::filesystem::exists(stage / "frames-00000000.bin") && !std::filesystem::exists(stage / "complete.bin"),
            "A stream starting after provider sample zero must remain incomplete");
    }

    for (const std::int64_t start : {-1, 0}) {
        const auto stage = root / ("zero-coverage-" + std::to_string(start));
        StreamPackets packets(stage, rate, 60, 1, samples, names);
        const std::array frames {Frame{start, interval, {.5f, -.25f}},
            Frame{interval, samples, {.5f, -.25f}}};
        packets.emit(samples, frames);
        expect_packet(stage / "frames-00000000.bin", expected_batch(0, samples, frames));
        packets.complete(samples, frames.size());
        std::string complete = "BUBOAFC1";
        for (const auto word : {1u, 2u, samples}) append_le(complete, word);
        expect_packet(stage / "complete.bin", complete);
    }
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
    constexpr auto prefixCount = kMaxValues / kMaxWeights - kMaxBatchFrames;
    constexpr auto oversizedCount = kMaxBatchFrames + 1;
    constexpr auto wideRate = 48000u, wideInterval = wideRate / 60;
    constexpr auto admittedCount = prefixCount + kMaxBatchFrames;
    constexpr auto wideSamples = static_cast<std::uint32_t>(admittedCount * wideInterval);
    std::vector<Frame> wideFrames;
    for (std::size_t index = 0; index < prefixCount + oversizedCount; ++index) {
        const auto start = static_cast<std::int64_t>(index) * wideInterval;
        wideFrames.push_back({start, start + wideInterval, std::vector<float>(kMaxWeights, .5f)});
    }
    StreamPackets bounded(root / "bounded", wideRate, 60, 1, wideSamples, wide);
    const auto remaining = std::span(wideFrames).subspan(prefixCount);
    bounded.emit(wideSamples, std::span(wideFrames).first(prefixCount));
    require(remaining.size() == 257, "The fixture must exceed the session value cap by one frame");
    const auto lastBatch = root / "bounded/frames-00000007.bin";
    reject([&] { bounded.emit(wideSamples, remaining); }, "Invalid streaming batch limits");
    require(!std::filesystem::exists(lastBatch), "The session value cap published an oversized batch");
    bounded.emit(wideSamples, remaining.first(kMaxBatchFrames));
    require(std::filesystem::file_size(lastBatch) == 20 + kMaxBatchFrames * (16 + 4 * kMaxWeights),
        "The otherwise identical 256-frame batch must fit the session value cap");
    bounded.complete(wideSamples, admittedCount);
    std::string wideComplete = "BUBOAFC1";
    for (const auto word : {8u, static_cast<std::uint32_t>(admittedCount), wideSamples}) append_le(wideComplete, word);
    expect_packet(root / "bounded/complete.bin", wideComplete);
}
}

int main(int argc, char** argv) {
    try {
        require(argc == 2, "Usage: audio2face-stream-packets-test NEW_OUTPUT_DIRECTORY");
        const std::filesystem::path root(argv[1]);
        require(std::filesystem::create_directory(root), "Test output must be fresh");
        test_stop_control();
        test_publish_collisions(root);
        test_offline_packet(root);
        test_zero_coverage(root);
        test_packets(root);
        std::cout << "Audio2Face packet and stop-control tests passed without an SDK or models.\n";
        return 0;
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
