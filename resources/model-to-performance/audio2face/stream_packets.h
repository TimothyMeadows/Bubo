#pragma once

#include <algorithm>
#include <bit>
#include <cerrno>
#include <cmath>
#include <cstdio>
#include <cstdint>
#include <fcntl.h>
#include <filesystem>
#include <limits>
#include <memory>
#include <ostream>
#include <span>
#include <stdexcept>
#include <streambuf>
#include <string>
#include <system_error>
#include <utility>
#include <vector>

#if defined(_WIN32)
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <io.h>
#include <sys/stat.h>
#include <windows.h>
#elif defined(__linux__)
#include <linux/fs.h>
#include <sys/syscall.h>
#include <unistd.h>
#else
#error "Audio2Face packet publication requires Windows or Linux"
#endif

namespace bubo_audio2face {
constexpr std::size_t kMaxFrames = 24004;
constexpr std::size_t kMaxWeights = 512;
constexpr std::size_t kMaxValues = 1000000;
constexpr std::size_t kMaxBatchFrames = 256;
static_assert(std::endian::native == std::endian::little && sizeof(float) == 4 && std::numeric_limits<float>::is_iec559);

inline void require(bool condition, const char* message) {
    if (!condition) throw std::runtime_error(message);
}

template <typename Type> void write(std::ostream& stream, Type value) {
    stream.write(reinterpret_cast<const char*>(&value), sizeof(value));
}

struct NamedWeight {
    std::uint8_t group{};
    std::string name;
};

struct Frame {
    std::int64_t current;
    std::int64_t next;
    std::vector<float> weights;
};

inline void write_names(std::ostream& output, std::span<const NamedWeight> names) {
    for (const auto& weight : names) {
        write(output, weight.group);
        write(output, static_cast<std::uint8_t>(weight.name.size()));
        output.write(weight.name.data(), weight.name.size());
    }
}

inline void write_frame(std::ostream& output, const Frame& frame) {
    write(output, frame.current);
    write(output, frame.next);
    for (const auto weight : frame.weights) write(output, weight);
}

namespace stream_packet_files {
inline std::FILE* create_pending(const std::filesystem::path& path) {
#ifdef _WIN32
    const auto descriptor = _wopen(path.c_str(), _O_WRONLY | _O_CREAT | _O_EXCL | _O_BINARY | _O_NOINHERIT,
        _S_IREAD | _S_IWRITE);
#else
    const auto descriptor = ::open(path.c_str(), O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0600);
#endif
    if (descriptor == -1)
        throw std::system_error(errno, std::generic_category(), "Unable to exclusively create pending Audio2Face packet");
#ifdef _WIN32
    if (auto* file = _fdopen(descriptor, "wb")) return file;
    const auto error = errno;
    _close(descriptor);
#else
    if (auto* file = ::fdopen(descriptor, "wb")) return file;
    const auto error = errno;
    ::close(descriptor);
#endif
    throw std::system_error(error, std::generic_category(), "Unable to own pending Audio2Face packet");
}

inline void publish_closed(const std::filesystem::path& pending, const std::filesystem::path& path) {
#ifdef _WIN32
    if (!::MoveFileExW(pending.c_str(), path.c_str(), 0))
        throw std::system_error(static_cast<int>(::GetLastError()), std::system_category(),
            "Unable to publish closed Audio2Face packet without replacement");
#else
    if (::syscall(SYS_renameat2, AT_FDCWD, pending.c_str(), AT_FDCWD, path.c_str(), RENAME_NOREPLACE) != 0)
        throw std::system_error(errno, std::generic_category(),
            "Unable to publish closed Audio2Face packet without replacement");
#endif
}

// Keep the offline take on the same buffered descriptor from exclusive creation until close.
class PacketBuffer final : public std::streambuf {
public:
    explicit PacketBuffer(std::FILE* file) : file_(file) {}

private:
    std::streamsize xsputn(const char* bytes, std::streamsize length) override {
        return static_cast<std::streamsize>(std::fwrite(bytes, 1, static_cast<std::size_t>(length), file_));
    }

    int_type overflow(int_type character) override {
        if (traits_type::eq_int_type(character, traits_type::eof())) return traits_type::not_eof(character);
        return std::fputc(traits_type::to_char_type(character), file_) == EOF ? traits_type::eof() : character;
    }

    int sync() override { return std::fflush(file_); }
    std::FILE* file_;
};

template <typename WritePacket> void publish(const std::filesystem::path& path, WritePacket writePacket) {
    auto pending = path;
    pending += ".pending";
    std::unique_ptr<std::FILE, decltype(&std::fclose)> file(create_pending(pending), std::fclose);
    {
        PacketBuffer buffer(file.get());
        std::ostream output(&buffer);
        output.exceptions(std::ios::failbit | std::ios::badbit);
        writePacket(output);
    }
    if (std::fclose(file.release()) != 0)
        throw std::system_error(errno, std::generic_category(), "Unable to close pending Audio2Face packet");
    publish_closed(pending, path);
}
} // namespace stream_packet_files

inline void write_offline_packet(const std::filesystem::path& path, std::uint32_t rate, std::uint32_t samples,
    std::uint32_t numerator, std::uint32_t denominator, std::span<const NamedWeight> names, std::span<const Frame> frames) {
    stream_packet_files::publish(path, [&](std::ostream& output) {
        output.write("BUBOA2F1", 8);
        write(output, rate);
        write(output, numerator);
        write(output, denominator);
        write(output, samples);
        write(output, static_cast<std::uint32_t>(names.size()));
        write(output, static_cast<std::uint32_t>(frames.size()));
        write_names(output, names);
        for (const auto& frame : frames) write_frame(output, frame);
    });
}

// The caller owns the parent attempt. This writer exclusively creates its result directory,
// publishes only closed packets, and leaves incomplete files available for diagnosis.
class StreamPackets {
public:
    StreamPackets(std::filesystem::path root, std::uint32_t rate, std::uint32_t numerator,
        std::uint32_t denominator, std::uint32_t samples, std::span<const NamedWeight> names)
        : root_(std::move(root)), rate_(rate), samples_(samples), width_(names.size()) {
        require(rate >= 8000 && rate <= 96000 && samples > 0 && samples <= rate * 100
            && denominator > 0 && denominator <= 1001 && numerator == 60 * denominator
            && width_ > 0 && width_ <= kMaxWeights, "Unsupported streaming result layout");
        for (const auto& name : names)
            require(name.group <= 1 && !name.name.empty() && name.name.size() <= 128, "Invalid streaming solver name");
        interval_ = (static_cast<std::int64_t>(rate) * denominator + numerator - 1) / numerator;
        require(std::filesystem::create_directory(root_), "Streaming result directory must be fresh");
        stream_packet_files::publish(root_ / "open.bin", [&](std::ostream& output) {
            output.write("BUBOAFS1", 8);
            write(output, rate);
            write(output, numerator);
            write(output, denominator);
            write(output, samples);
            write(output, static_cast<std::uint32_t>(width_));
            write_names(output, names);
        });
    }

    StreamPackets(const StreamPackets&) = delete;
    StreamPackets& operator=(const StreamPackets&) = delete;

    void emit(std::uint32_t acceptedSamples, std::span<const Frame> frames) {
        require(!completed_ && acceptedSamples > 0 && acceptedSamples >= lastAccepted_ && acceptedSamples <= samples_
            && frames.size() <= std::min(kMaxFrames, kMaxValues / width_) - frames_, "Invalid streaming batch limits");
        if (frames.empty()) return;

        auto previousNext = previousNext_;
        auto hasPrevious = frames_ != 0;
        for (const auto& frame : frames) {
            require(frame.current >= -30 * static_cast<std::int64_t>(rate_)
                && frame.next <= samples_ + 2 * interval_ && frame.current < frame.next
                && frame.next - frame.current <= interval_ + 1
                && (hasPrevious ? frame.current == previousNext : frame.current <= interval_)
                && (acceptedSamples == samples_ || frame.current <= static_cast<std::int64_t>(acceptedSamples))
                && frame.weights.size() == width_, "Invalid streaming callback timing or width");
            for (const auto weight : frame.weights)
                require(std::isfinite(weight) && std::abs(weight) <= 16.0f, "Invalid streaming callback weight");
            previousNext = frame.next;
            hasPrevious = true;
        }

        while (!frames.empty()) {
            const auto batch = frames.first(std::min(kMaxBatchFrames, frames.size()));
            const auto suffix = std::to_string(batches_);
            const auto path = root_ / ("frames-" + std::string(8 - suffix.size(), '0') + suffix + ".bin");
            stream_packet_files::publish(path, [&](std::ostream& output) {
                output.write("BUBOAFB1", 8);
                write(output, batches_);
                write(output, acceptedSamples);
                write(output, static_cast<std::uint32_t>(batch.size()));
                for (const auto& frame : batch) write_frame(output, frame);
            });
            ++batches_;
            frames_ += batch.size();
            frames = frames.subspan(batch.size());
        }
        lastAccepted_ = acceptedSamples;
        previousNext_ = previousNext;
    }

    void complete(std::uint32_t consumedSamples, std::size_t expectedFrames) {
        require(!completed_ && consumedSamples == samples_ && frames_ > 0 && frames_ == expectedFrames
            && previousNext_ >= samples_ - interval_, "Incomplete streaming callback results");
        stream_packet_files::publish(root_ / "complete.bin", [&](std::ostream& output) {
            output.write("BUBOAFC1", 8);
            write(output, batches_);
            write(output, static_cast<std::uint32_t>(frames_));
            write(output, samples_);
        });
        completed_ = true;
    }

private:
    std::filesystem::path root_;
    std::uint32_t rate_;
    std::uint32_t samples_;
    std::size_t width_;
    std::int64_t interval_{};
    std::int64_t previousNext_{};
    std::uint32_t lastAccepted_{};
    std::uint32_t batches_{};
    std::size_t frames_{};
    bool completed_{};
};
} // namespace bubo_audio2face
