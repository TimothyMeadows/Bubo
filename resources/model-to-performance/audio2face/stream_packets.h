#pragma once

#include <algorithm>
#include <bit>
#include <cmath>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <limits>
#include <span>
#include <stdexcept>
#include <string>
#include <utility>
#include <vector>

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
        publish("open.bin", [&](std::ostream& output) {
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
            publish("frames-" + std::string(8 - suffix.size(), '0') + suffix + ".bin", [&](std::ostream& output) {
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
        publish("complete.bin", [&](std::ostream& output) {
            output.write("BUBOAFC1", 8);
            write(output, batches_);
            write(output, static_cast<std::uint32_t>(frames_));
            write(output, samples_);
        });
        completed_ = true;
    }

private:
    template <typename WritePacket> void publish(const std::string& name, WritePacket writePacket) const {
        const auto path = root_ / name;
        auto pending = path;
        pending += ".pending";
        require(!std::filesystem::exists(std::filesystem::symlink_status(path))
            && !std::filesystem::exists(std::filesystem::symlink_status(pending)), "Streaming packet destination must be fresh");
        std::ofstream output(pending, std::ios::binary);
        output.exceptions(std::ios::failbit | std::ios::badbit);
        writePacket(output);
        output.close();
        std::filesystem::rename(pending, path);
    }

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
