#include "../resources/model-to-performance/audio2face/pcm_packet.h"

#include <fstream>
#include <iostream>
#include <sstream>

namespace {
using namespace bubo_audio2face;

PcmAudio parse(std::string bytes, std::optional<std::string_view> expected = std::nullopt) {
    std::istringstream input(std::move(bytes), std::ios::binary);
    return read_pcm(input, expected);
}

template<typename Action> void rejects(Action action, std::string_view reason) {
    try { action(); }
    catch (const std::runtime_error& error) {
        require(std::string_view(error.what()).find(reason) != std::string_view::npos, "Unexpected PCM rejection reason");
        return;
    }
    throw std::runtime_error("An invalid PCM packet was accepted");
}

void test_pcm() {
    constexpr std::string_view digest = "8e5b531a3735612c010bdbb8a2135fe843888beba75d0526a0d834ab3a16b687";
    constexpr std::string_view nanDigest = "968a8f2360b7d0716643160c6e5cc66daeb0c083c539d7dc45063755fb8dc6ab";
    const std::string original{"BUBOPCM1\x80\x3e\0\0\x02\0\0\0\0\0\0\x3f\0\0\x80\xbe", 24};
    std::istringstream source(original, std::ios::binary);
    const auto verified = read_pcm(source, digest);
    require(verified.rate == 16000 && verified.samples == std::vector{0.5f, -0.25f}, "The exact admitted audio differs");

    auto replaced = original;
    replaced[18] = '\x80';
    require(parse(replaced).samples == std::vector{1.f, -0.25f}, "The legacy format must accept another valid take");
    rejects([&] { parse(replaced, digest); }, "admitted packet digest");
    source.str(replaced);
    require(verified.samples == std::vector{0.5f, -0.25f}, "A changed input must not alter the owned bytes supplied to the solver");

    auto changedRate = original;
    changedRate[8] = '\xc0';
    changedRate[9] = '\x5d';
    rejects([&] { parse(changedRate, digest); }, "admitted packet digest");
    rejects([&] { parse(original, "not a digest"); }, "lowercase SHA-256");
    auto uppercaseDigest = std::string(digest);
    uppercaseDigest[0] = 'A';
    rejects([&] { parse(original, uppercaseDigest); }, "lowercase SHA-256");
    rejects([&] { parse(original.substr(0, 20), digest); }, "unmatched file length");
    rejects([&] { parse(original + '\0', digest); }, "unmatched file length");
    auto nonfinite = original;
    nonfinite[18] = '\xc0';
    nonfinite[19] = '\x7f';
    rejects([&] { parse(nonfinite, nanDigest); }, "Invalid normalized PCM");
}
}

int main(int argc, char** argv) {
    try {
        if (argc > 1) {
            const std::string_view mode = argv[1];
            require((mode == "--offline-fixture" && (argc == 3 || argc == 4))
                || (mode == "--legacy-fixture" && argc == 3), "Invalid buffered PCM fixture invocation");
            const auto explicitDigest = argc == 4 ? std::optional<std::string_view>(argv[3]) : std::nullopt;
            const auto expected = mode == "--legacy-fixture" ? std::nullopt : offline_pcm_digest(explicitDigest);
            std::ifstream input(argv[2], std::ios::binary);
            read_pcm(input, expected);
            return 0;
        }
        test_pcm();
        std::cout << "Audio2Face PCM custody tests passed without an SDK or models.\n";
        return 0;
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
