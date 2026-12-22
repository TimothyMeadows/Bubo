#pragma once

#ifdef __linux__
#include "stream_packets.h"

#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <span>
#include <string>
#include <vector>
#include <sys/stat.h>
#include <sys/sysmacros.h>

namespace bubo_audio2face {

// PT_NOTE lets the host distinguish guarded workers from earlier OpenSSL
// builds without loading the worker. Legacy no-OpenSSL workers remain usable.
struct LinuxCryptoGuardNote {
    std::uint32_t ownerSize, descriptionSize, type;
    char owner[12];
    std::uint32_t version;
};
static_assert(sizeof(LinuxCryptoGuardNote) == 28);

[[gnu::used, gnu::section(".note.bubo.audio2face"), gnu::aligned(4)]]
static constexpr LinuxCryptoGuardNote linuxCryptoGuardNote{9, 4, 0xb0a20001, "BUBO-A2F", 1};

inline void require_linux_crypto_mapping(std::span<const std::uintptr_t> symbols) {
    constexpr auto error = "Linux Audio2Face PCM crypto is not mapped from the inventoried companion libcrypto.so.3";
    const auto worker = std::filesystem::read_symlink("/proc/self/exe");
    require(worker.is_absolute(), error);
    const auto companion = worker.parent_path() / "libcrypto.so.3";
    struct stat expected{};
    require(lstat(companion.c_str(), &expected) == 0 && S_ISREG(expected.st_mode), error);

    // A name from dladdr alone no longer identifies the opened object if a
    // path was replaced. Compare the executable pages' mapped device and inode.
    std::ifstream maps("/proc/self/maps");
    require(maps.is_open(), error);
    std::vector<bool> found(symbols.size());
    for (std::string line; std::getline(maps, line);) {
        unsigned long long begin{}, end{}, offset{}, inode{};
        unsigned int deviceMajor{}, deviceMinor{};
        char permissions[5]{};
        if (std::sscanf(line.c_str(), "%llx-%llx %4s %llx %x:%x %llu",
                &begin, &end, permissions, &offset, &deviceMajor, &deviceMinor, &inode) != 7
            || permissions[2] != 'x' || inode != expected.st_ino
            || deviceMajor != major(expected.st_dev) || deviceMinor != minor(expected.st_dev))
            continue;
        for (std::size_t index = 0; index < symbols.size(); ++index)
            if (symbols[index] >= begin && symbols[index] < end) found[index] = true;
    }
    require(maps.eof() && !maps.bad() && std::all_of(found.begin(), found.end(), [](bool match) { return match; }), error);
}

} // namespace bubo_audio2face
#endif
