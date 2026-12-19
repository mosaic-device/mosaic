#include "../cues.hpp"
#include "../playback.hpp"
#include "../wav.hpp"

#include <cassert>
#include <cstdio>
#include <initializer_list>
#include <string>
#include <string_view>
#include <vector>

using namespace mosaic::features::audio_cues;
using mosaic::events::Status;

namespace {
using Bytes = std::vector<uint8_t>;

void put16(Bytes& bytes, uint16_t value) {
    bytes.push_back(static_cast<uint8_t>(value));
    bytes.push_back(static_cast<uint8_t>(value >> 8));
}
void put32(Bytes& bytes, uint32_t value) {
    put16(bytes, static_cast<uint16_t>(value));
    put16(bytes, static_cast<uint16_t>(value >> 16));
}
void tag(Bytes& bytes, std::string_view text) {
    bytes.insert(bytes.end(), text.begin(), text.end());
}
void format_chunk(Bytes& bytes, uint16_t encoding = 1, uint16_t channels = 1, uint16_t bits = 16) {
    tag(bytes, "fmt ");
    put32(bytes, 16);
    put16(bytes, encoding);
    put16(bytes, channels);
    put32(bytes, 22050);
    put32(bytes, 22050 * channels * bits / 8);
    put16(bytes, static_cast<uint16_t>(channels * bits / 8));
    put16(bytes, bits);
}
void data_chunk(Bytes& bytes, const Bytes& samples) {
    tag(bytes, "data");
    put32(bytes, static_cast<uint32_t>(samples.size()));
    bytes.insert(bytes.end(), samples.begin(), samples.end());
}
Bytes riff(const Bytes& chunks) {
    Bytes bytes;
    tag(bytes, "RIFF");
    put32(bytes, static_cast<uint32_t>(4 + chunks.size()));
    tag(bytes, "WAVE");
    bytes.insert(bytes.end(), chunks.begin(), chunks.end());
    return bytes;
}
const Bytes kSamples { 1, 0, 2, 0, 3, 0 };

void parses_a_plain_wav() {
    Bytes chunks;
    format_chunk(chunks);
    data_chunk(chunks, kSamples);
    const Bytes file = riff(chunks);
    Pcm pcm;
    assert(parse_wav(file, pcm));
    assert(pcm.sample_rate == 22050 && pcm.channels == 1 && pcm.bits_per_sample == 16);
    assert(pcm.samples.size() == kSamples.size() && pcm.samples.data() == file.data() + 44);
}

void skips_other_chunks_with_padding() {
    Bytes chunks;
    format_chunk(chunks);
    tag(chunks, "LIST");
    put32(chunks, 3); // Odd length: one pad byte follows.
    chunks.insert(chunks.end(), { 'a', 'b', 'c', 0 });
    data_chunk(chunks, kSamples);
    const Bytes file = riff(chunks); // Samples point into it.
    Pcm pcm;
    assert(parse_wav(file, pcm));
    assert(pcm.samples.size() == kSamples.size() && pcm.samples[0] == 1);
}

void rejects_anything_else() {
    Pcm untouched;
    untouched.sample_rate = 7;
    const auto rejected = [&](const Bytes& file) {
        Pcm pcm = untouched;
        return !parse_wav(file, pcm) && pcm.sample_rate == 7;
    };
    assert(rejected({ }));
    assert(rejected({ 'R', 'I', 'F', 'F' }));
    {
        Bytes chunks;
        format_chunk(chunks);
        data_chunk(chunks, kSamples);
        Bytes file = riff(chunks);
        file[8] = 'X'; // Not WAVE.
        assert(rejected(file));
    }
    {
        Bytes chunks; // No format chunk before the samples.
        data_chunk(chunks, kSamples);
        assert(rejected(riff(chunks)));
    }
    {
        Bytes chunks; // Compressed, not PCM.
        format_chunk(chunks, 2);
        data_chunk(chunks, kSamples);
        assert(rejected(riff(chunks)));
    }
    {
        Bytes chunks; // Stereo 16-bit frames are 4 bytes; 6 bytes is not whole frames.
        format_chunk(chunks, 1, 2);
        data_chunk(chunks, kSamples);
        assert(rejected(riff(chunks)));
    }
    {
        Bytes chunks; // The data chunk claims more bytes than the file has.
        format_chunk(chunks);
        data_chunk(chunks, kSamples);
        Bytes file = riff(chunks);
        file.resize(file.size() - 2);
        assert(rejected(file));
    }
    {
        Bytes chunks; // No data chunk at all.
        format_chunk(chunks);
        assert(rejected(riff(chunks)));
    }
}

// The firmware embeds these files; each must parse into the format playback opens.
void committed_cues_parse(int count, char** paths) {
    assert(count == 2);
    for (int i = 0; i < count; ++i) {
        std::FILE* file = std::fopen(paths[i], "rb");
        assert(file);
        Bytes bytes;
        for (int c; (c = std::fgetc(file)) != EOF;)
            bytes.push_back(static_cast<uint8_t>(c));
        std::fclose(file);
        Pcm pcm;
        assert(parse_wav(bytes, pcm));
        assert(pcm.sample_rate == 22050 && pcm.channels == 1 && pcm.bits_per_sample == 16);
        assert(!pcm.samples.empty());
    }
}

void status_cues() {
    // The first connection after starting chimes; reconnecting after a drop does not.
    StatusCues cues;
    assert(!cues.on_status(Status::error));
    assert(cues.on_status(Status::connected) == Cue::connected);
    assert(!cues.on_status(Status::error));
    assert(!cues.on_status(Status::connected));
    assert(!cues.on_status(Status::disconnected));
    assert(!cues.on_status(Status::connected));
    // Finishing pairing always chimes, even after an earlier connection.
    assert(!cues.on_status(Status::pairing));
    assert(cues.on_status(Status::connected) == Cue::connected);
    // A fresh start pairing for the first time chimes once.
    StatusCues fresh;
    assert(!fresh.on_status(Status::pairing));
    assert(fresh.on_status(Status::connected) == Cue::connected);
    // Errors and pairing are never heard.
    for (Status status : { Status::error, Status::pairing, Status::disconnected })
        assert(!StatusCues { }.on_status(status));
    // A burst of notifications chimes once, for the first.
    assert(notification_cue(true) == Cue::notification);
    assert(!notification_cue(false));
    // A notification action's success sounds like pairing.
    static_assert(kActionSucceededCue == Cue::connected);
}

void volume_and_mute() {
    assert(clamp_volume(-5) == 0);
    assert(clamp_volume(0) == 0);
    assert(clamp_volume(42) == 42);
    assert(clamp_volume(250) == kMaxVolume);
    assert(kDefaultVolume > 0 && kDefaultVolume <= kMaxVolume);
    assert(Output { }.audible());
    // Mute silences at any volume, and zero volume is silent too.
    for (int volume : { 0, 1, 60, 100 })
        assert(!(Output { .volume = static_cast<uint8_t>(volume), .muted = true }.audible()));
    assert(!(Output { .volume = 0, .muted = false }.audible()));
    assert((Output { .volume = 1, .muted = false }.audible()));
}

// Records what playback asks of the speaker; "fail" names a call that fails.
struct RecordingSpeaker final : Speaker {
    std::vector<std::string> calls;
    std::string fail;
    Bytes written;
    size_t silent = 0;
    uint8_t volume = 0;
    bool open(const Pcm& format) override {
        assert(format.sample_rate == 1000 && format.channels == 1 && format.bits_per_sample == 16);
        calls.emplace_back("open");
        return fail != "open";
    }
    bool set_volume(uint8_t percent) override {
        volume = percent;
        calls.emplace_back("volume");
        return fail != "volume";
    }
    bool write(uint8_t* bytes, size_t size) override {
        assert(size > 0 && size <= kChunkBytes);
        bool zero = true;
        for (size_t i = 0; i < size; ++i)
            zero = zero && bytes[i] == 0;
        if (zero)
            silent += size;
        else
            written.insert(written.end(), bytes, bytes + size);
        bytes[0] = 0xEE; // Scaling in place must not touch the cue.
        calls.emplace_back("write");
        return fail != "write";
    }
    void close() override {
        calls.emplace_back("close");
    }
};
int audible_checks = 0;
int mute_after = -1;
bool audible() {
    return mute_after < 0 || audible_checks++ < mute_after;
}

void plays_with_lead_and_tail_silence() {
    // 1 kHz mono 16-bit: 2 bytes per ms, so 100 lead bytes and 160 tail bytes.
    Bytes samples(1200, 0x11);
    const Pcm pcm { .sample_rate = 1000, .channels = 1, .bits_per_sample = 16, .samples = samples };
    mute_after = -1;
    RecordingSpeaker speaker;
    play(pcm, 42, speaker, audible);
    assert(speaker.calls.front() == "open" && speaker.calls[1] == "volume" && speaker.calls.back() == "close");
    assert(speaker.volume == 42 && speaker.written == samples);
    assert(speaker.silent == (kLeadMs + kTailMs) * 2);
    assert(samples[0] == 0x11);

    // Muting partway stops the cue at a chunk boundary, then still flushes the tail.
    audible_checks = 0;
    mute_after = 2; // The start check and the first chunk.
    RecordingSpeaker muted;
    play(pcm, 42, muted, audible);
    assert(muted.written.size() == kChunkBytes && muted.silent == (kLeadMs + kTailMs) * 2);
    assert(muted.calls.back() == "close");

    // Silent from the start: the speaker never opens.
    audible_checks = 0;
    mute_after = 0;
    RecordingSpeaker never;
    play(pcm, 42, never, audible);
    assert(never.calls.empty());
    mute_after = -1;

    // Failures stop playback, and an opened speaker is always closed.
    RecordingSpeaker unopened;
    unopened.fail = "open";
    play(pcm, 42, unopened, audible);
    assert(unopened.calls == std::vector<std::string> { "open" });
    RecordingSpeaker no_volume;
    no_volume.fail = "volume";
    play(pcm, 42, no_volume, audible);
    assert((no_volume.calls == std::vector<std::string> { "open", "volume", "close" }));
    RecordingSpeaker broken;
    broken.fail = "write";
    play(pcm, 42, broken, audible);
    assert((broken.calls == std::vector<std::string> { "open", "volume", "write", "close" }));
}
} // namespace

int main(int argc, char** argv) {
    parses_a_plain_wav();
    skips_other_chunks_with_padding();
    rejects_anything_else();
    committed_cues_parse(argc - 1, argv + 1);
    status_cues();
    volume_and_mute();
    plays_with_lead_and_tail_silence();
}
