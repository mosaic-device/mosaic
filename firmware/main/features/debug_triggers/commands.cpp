#include "commands.hpp"

#include "../../events/bus.hpp"
#include "../notifications/store.hpp"
#include "../settings/service.hpp"

#include <array>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <ctime>
#include <string>

namespace mosaic::features::debug_triggers {
namespace {
    namespace events = mosaic::events;

    // A burst sends this many unless told otherwise, and at most kBurstMax: enough to fill the
    // waiting list and drop the oldest.
    constexpr long kBurstDefault = 5;
    constexpr long kBurstMax = 32;

    // A notification as the server would send one, stored and announced like one, with a new
    // ID each time.
    esp_err_t send_sample(const std::string& title, const char* text) {
        static unsigned count = 0;
        notifications::Notification n;
        notifications::copy_text(n.id, "debug-" + std::to_string(++count));
        notifications::copy_text(n.source, "Mosaic");
        notifications::copy_text(n.title, title);
        notifications::copy_text(n.text, text);
        const std::time_t now = std::time(nullptr);
        n.occurred_at = now > 0 ? now : 1;
        bool first = false;
        notifications::store::accept(n, first);
        return events::post_notification(first);
    }

    // Several at once, as GitHub often sends them, numbered so their order shows.
    esp_err_t send_burst(long count) {
        for (long i = 1; i <= count; ++i) {
            const esp_err_t err = send_sample("Sample " + std::to_string(i) + " of " + std::to_string(count),
                "One of several sent at once from the debug console. Each waits its turn, oldest first.");
            if (err != ESP_OK)
                return err;
        }
        return ESP_OK;
    }

    // The burst size, from 1 to kBurstMax. False for anything else.
    bool parse_count(const char* text, long& count) {
        char* end = nullptr;
        count = std::strtol(text, &end, 10);
        return *text != '\0' && *end == '\0' && count >= 1 && count <= kBurstMax;
    }

    int trigger(int argc, char** argv) {
        events::Status status;
        long count = kBurstDefault;
        esp_err_t err;
        if (argc == 2 && std::strcmp(argv[1], "notification") == 0) {
            err = send_sample(
                "Sample notification", "Sent from the debug console. Notifications from the server look the same.");
        } else if ((argc == 2 || argc == 3) && std::strcmp(argv[1], "burst") == 0
            && (argc == 2 || parse_count(argv[2], count))) {
            err = send_burst(count);
        } else if (argc == 2 && events::parse(argv[1], status)) {
            err = events::set_status(status);
        } else {
            std::printf("usage: trigger notification|burst [1-%ld]|pairing|connected|disconnected|error|update|"
                        "reconnecting\n",
                kBurstMax);
            return 1;
        }
        if (err != ESP_OK) {
            std::printf("not posted: %s\n", esp_err_to_name(err));
            return 1;
        }
        return 0;
    }

    int volume(int argc, char** argv) {
        if (argc == 2) {
            char* end = nullptr;
            const long percent = std::strtol(argv[1], &end, 10);
            if (*argv[1] == '\0' || *end != '\0' || percent < settings::kVolumeMin || percent > 100) {
                std::printf("usage: volume [10-100]\n");
                return 1;
            }
            // Set directly, unlike the screen, so it works while sounds are off too.
            auto current = settings::current();
            current.volume = static_cast<uint8_t>(percent);
            settings::set(current);
        } else if (argc != 1) {
            std::printf("usage: volume [10-100]\n");
            return 1;
        }
        std::printf("volume %u%%\n", settings::current().volume);
        return 0;
    }

    int mute(int argc, char** argv) {
        auto current = settings::current();
        if (argc == 2 && (std::strcmp(argv[1], "on") == 0 || std::strcmp(argv[1], "off") == 0)) {
            current.muted = std::strcmp(argv[1], "on") == 0;
            settings::set(current);
        } else if (argc != 1) {
            std::printf("usage: mute [on|off]\n");
            return 1;
        }
        std::printf("mute %s\n", settings::current().muted ? "on" : "off");
        return 0;
    }

    constexpr Command kCommands[] = {
        { "trigger",
            "Post a notification, a burst of them, or set status: pairing, connected, disconnected, error, update "
            "or reconnecting",
            "<event>", trigger },
        { "volume", "Show or set the saved cue volume (10-100)", "[10-100]", volume },
        { "mute", "Show or set the saved cue muting", "[on|off]", mute },
    };
} // namespace

std::span<const Command> commands() {
    return kCommands;
}

int execute(char* line, std::span<const Command> available) {
    // More words than this are ignored; no command takes more than one argument.
    std::array<char*, 8> argv { };
    int argc = 0;
    const auto blank = [](char c) { return c == ' ' || c == '\t' || c == '\r' || c == '\n'; };
    for (char* at = line; *at && argc < static_cast<int>(argv.size());) {
        while (*at && blank(*at))
            *at++ = '\0';
        if (!*at)
            break;
        argv[argc++] = at;
        while (*at && !blank(*at))
            ++at;
        if (*at)
            *at++ = '\0';
    }
    if (argc == 0)
        return 0;
    for (const Command& command : available)
        if (std::strcmp(command.name, argv[0]) == 0)
            return command.run(argc, argv.data());
    std::printf("commands:\n");
    for (const Command& command : available)
        std::printf("  %s %s: %s\n", command.name, command.hint, command.help);
    return 1;
}

} // namespace mosaic::features::debug_triggers
