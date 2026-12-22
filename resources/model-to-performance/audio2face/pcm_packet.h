#pragma once

#include "stream_packets.h"

#include <algorithm>
#include <array>
#include <bit>
#include <cmath>
#include <cstddef>
#include <cstdlib>
#include <cstring>
#include <istream>
#include <limits>
#include <memory>
#include <optional>
#include <string_view>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <bcrypt.h>
#else
#include <openssl/crypto.h>
#include <openssl/evp.h>
#endif

namespace bubo_audio2face {

struct PcmAudio {
    std::uint32_t rate;
    std::vector<float> samples;
};

inline std::optional<std::string_view> offline_pcm_digest(std::optional<std::string_view> explicitDigest) {
    const auto* admitted = std::getenv("BUBO_AUDIO2FACE_PCM_SHA256");
    if (!admitted) return explicitDigest;
    const std::string_view digest(admitted);
    require(!explicitDigest || *explicitDigest == digest, "Explicit PCM digest differs from the admitted packet digest");
    return digest;
}

inline std::array<unsigned char, 32> pcm_sha256(std::span<const std::byte> header, std::span<const std::byte> samples) {
    std::array<unsigned char, 32> digest{};
#ifdef _WIN32
    struct Handles {
        BCRYPT_ALG_HANDLE provider{};
        BCRYPT_HASH_HANDLE hash{};
        ~Handles() {
            if (hash) BCryptDestroyHash(hash);
            if (provider) BCryptCloseAlgorithmProvider(provider, 0);
        }
    } handles;
    require(BCryptOpenAlgorithmProvider(&handles.provider, BCRYPT_SHA256_ALGORITHM, nullptr, 0) >= 0
        && BCryptCreateHash(handles.provider, &handles.hash, nullptr, 0, nullptr, 0, 0) >= 0,
        "Unable to initialize the PCM digest");
    const auto update = [&](std::span<const std::byte> bytes) {
        require(BCryptHashData(handles.hash, reinterpret_cast<PUCHAR>(const_cast<std::byte*>(bytes.data())),
            static_cast<ULONG>(bytes.size()), 0) >= 0, "Unable to hash PCM bytes");
    };
    update(header);
    update(samples);
    require(BCryptFinishHash(handles.hash, digest.data(), static_cast<ULONG>(digest.size()), 0) >= 0,
        "Unable to finalize the PCM digest");
#else
    require(OPENSSL_init_crypto(OPENSSL_INIT_NO_LOAD_CONFIG, nullptr) == 1, "Unable to initialize PCM digest services");
    std::unique_ptr<EVP_MD_CTX, decltype(&EVP_MD_CTX_free)> context(EVP_MD_CTX_new(), EVP_MD_CTX_free);
    unsigned int length = 0;
    require(context && EVP_DigestInit_ex(context.get(), EVP_sha256(), nullptr) == 1
        && EVP_DigestUpdate(context.get(), header.data(), header.size()) == 1
        && EVP_DigestUpdate(context.get(), samples.data(), samples.size()) == 1
        && EVP_DigestFinal_ex(context.get(), digest.data(), &length) == 1 && length == digest.size(),
        "Unable to compute the PCM digest");
#endif
    return digest;
}

inline PcmAudio read_pcm(std::istream& input, std::optional<std::string_view> expected = std::nullopt) {
    static_assert(std::endian::native == std::endian::little && sizeof(float) == 4 && std::numeric_limits<float>::is_iec559);
    constexpr std::string_view hex = "0123456789abcdef";
    if (expected)
        require(expected->size() == 64 && expected->find_first_not_of(hex) == std::string_view::npos,
            "The expected PCM digest must be lowercase SHA-256");

    std::array<std::byte, 16> header{};
    require(static_cast<bool>(input.read(reinterpret_cast<char*>(header.data()), header.size()))
        && std::memcmp(header.data(), "BUBOPCM1", 8) == 0, "Missing or truncated PCM packet");
    std::uint32_t rate{}, count{};
    std::memcpy(&rate, header.data() + 8, sizeof(rate));
    std::memcpy(&count, header.data() + 12, sizeof(count));
    require(rate >= 8000 && rate <= 96000 && count >= 1 && count <= rate * 100, "Unsupported PCM bounds");
    const auto payloadStart = input.tellg();
    require(payloadStart == std::streampos(header.size()) && static_cast<bool>(input.seekg(0, std::ios::end))
        && input.tellg() == payloadStart + static_cast<std::streamoff>(count * sizeof(float))
        && static_cast<bool>(input.seekg(payloadStart)), "PCM packet has an unmatched file length");

    // The solver consumes this owned copy. Hashing a first pass and rereading the same
    // descriptor would still allow changed bytes from an in-place edit on Linux.
    PcmAudio audio{rate, std::vector<float>(count)};
    const auto payload = std::as_writable_bytes(std::span(audio.samples));
    require(static_cast<bool>(input.read(reinterpret_cast<char*>(payload.data()), payload.size())), "Truncated PCM samples");
    require(input.peek() == std::char_traits<char>::eof() && input.eof() && !input.bad(), "PCM packet has extra or unreadable data");
    if (expected) {
        const auto digest = pcm_sha256(header, payload);
        for (std::size_t index = 0; index < digest.size(); ++index)
            require((*expected)[2 * index] == hex[digest[index] >> 4] && (*expected)[2 * index + 1] == hex[digest[index] & 15],
                "PCM bytes differ from the admitted packet digest");
    }
    require(std::all_of(audio.samples.begin(), audio.samples.end(), [](float sample) {
        return std::isfinite(sample) && std::abs(sample) <= 1.0f;
    }), "Invalid normalized PCM");
    return audio;
}

} // namespace bubo_audio2face
