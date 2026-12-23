#pragma once

#include <array>
#include <cerrno>
#include <cstddef>
#include <optional>
#include <stdexcept>
#include <string_view>
#include <system_error>

#if defined(_WIN32)
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#elif defined(__linux__)
#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>
#else
#error "Audio2Face stop control requires Windows or Linux"
#endif

namespace bubo_audio2face {
inline constexpr int cooperative_stop_exit = 42;

// The owned guardian is the only writer. Do not wait on an idle pipe or treat
// EOF as a stop, since older launchers close stdin without sending a command.
class StreamStopControl {
public:
#ifdef _WIN32
    using Pipe = HANDLE;
    static Pipe standard_input() { return ::GetStdHandle(STD_INPUT_HANDLE); }
#else
    using Pipe = int;
    static constexpr Pipe standard_input() { return STDIN_FILENO; }
#endif

    explicit StreamStopControl(Pipe input = standard_input()) : input_(input) {
#ifdef _WIN32
        active_ = input != nullptr && input != INVALID_HANDLE_VALUE && ::GetFileType(input) == FILE_TYPE_PIPE;
#else
        struct stat status {};
        if (::fstat(input, &status) != 0) {
            if (errno == EBADF) return;
            throw std::system_error(errno, std::generic_category(), "Inspect Audio2Face stop pipe");
        }
        if (!S_ISFIFO(status.st_mode)) return;
        const auto flags = ::fcntl(input, F_GETFL);
        if (flags == -1 || ::fcntl(input, F_SETFL, flags | O_NONBLOCK) == -1)
            throw std::system_error(errno, std::generic_category(), "Set nonblocking Audio2Face stop pipe");
        active_ = true;
#endif
    }

    StreamStopControl(const StreamStopControl&) = delete;
    StreamStopControl& operator=(const StreamStopControl&) = delete;

    std::optional<std::string_view> poll() {
        if (!active_) return std::nullopt;
        // Read one byte beyond the frame bound to reject queued trailing data.
        std::array<char, frame_size + 1> bytes;
        const auto count = read_available(bytes.data(), frame_size + 1 - used_);
        if (count > frame_size - used_) malformed();
        for (std::size_t index = 0; index < count; ++index) {
            const auto byte = bytes[index];
            if (!allowed_byte(used_, byte)) malformed();
            frame_[used_++] = byte;
        }
        if (used_ < frame_size) {
            if (!active_) require_no_partial();
            return std::nullopt;
        }

        if (read_available(bytes.data(), 1) != 0) malformed();
        active_ = false;
        return std::string_view(frame_.data() + prefix.size(), identity_size);
    }

    void require_no_partial() const {
        if (used_ != 0 && used_ != frame_size)
            throw std::runtime_error("Incomplete Audio2Face stop command");
    }

private:
    static constexpr std::string_view prefix = "stop ";
    static constexpr std::size_t job_id_size = 32;
    static constexpr std::size_t nonce_size = 32;
    static constexpr std::size_t identity_size = job_id_size + 1 + nonce_size;
    static constexpr std::size_t frame_size = prefix.size() + identity_size + 1;
    Pipe input_;
    bool active_{};
    std::array<char, frame_size> frame_{};
    std::size_t used_{};

    static bool allowed_byte(std::size_t offset, char byte) {
        if (offset < prefix.size()) return byte == prefix[offset];
        if (offset == prefix.size() + job_id_size) return byte == ' ';
        if (offset == frame_size - 1) return byte == '\n';
        return (byte >= '0' && byte <= '9') || (byte >= 'a' && byte <= 'f');
    }

    [[noreturn]] static void malformed() { throw std::runtime_error("Malformed Audio2Face stop command"); }

    std::size_t read_available(char* bytes, std::size_t capacity) {
#ifdef _WIN32
        // This worker is the sole reader of its inherited anonymous pipe.
        DWORD available = 0;
        if (!::PeekNamedPipe(input_, nullptr, 0, nullptr, &available, nullptr)) return windows_read_error();
        if (available == 0) return 0;
        const auto requested = available < capacity ? available : static_cast<DWORD>(capacity);
        DWORD count = 0;
        if (!::ReadFile(input_, bytes, requested, &count, nullptr)) return windows_read_error();
#else
        const auto count = ::read(input_, bytes, capacity);
        if (count < 0) {
            const auto error = errno;
            if (error == EAGAIN || error == EWOULDBLOCK || error == EINTR) return 0;
            throw std::system_error(error, std::generic_category(), "Read Audio2Face stop pipe");
        }
#endif
        if (count == 0) active_ = false;
        return static_cast<std::size_t>(count);
    }

#ifdef _WIN32
    std::size_t windows_read_error() {
        const auto error = ::GetLastError();
        if (error != ERROR_BROKEN_PIPE && error != ERROR_NO_DATA && error != ERROR_PIPE_NOT_CONNECTED)
            throw std::system_error(static_cast<int>(error), std::system_category(), "Read Audio2Face stop pipe");
        active_ = false;
        return 0;
    }
#endif
};
} // namespace bubo_audio2face
