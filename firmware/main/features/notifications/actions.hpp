#pragma once

#include "notification.hpp"

#include <array>
#include <cstddef>
#include <cstdint>
#include <optional>
#include <span>
#include <string_view>

namespace mosaic::features::notifications {

// A device-generated request ID: 32 lowercase hexadecimal digits.
using RequestId = std::array<char, 33>;
// Spells 16 random bytes as a request ID.
RequestId make_request_id(std::span<const uint8_t, 16> random);

// What the device asks the server to run (Notification Delivery Protocol, section 5).
struct ActionRequest {
    std::array<char, 64> notification_id { };
    std::array<char, 32> action_id { };
    RequestId request_id { };
};

enum class Outcome : uint8_t {
    succeeded,
    failed_retryable,
    failed_final,
    // Omitted, newer than this firmware, or malformed: neither success nor leave to try anew.
    unknown,
};

// The server's answer, as decoded. Strings end within their arrays.
struct ActionResult {
    std::array<char, 64> notification_id { };
    std::array<char, 32> action_id { };
    RequestId request_id { };
    Outcome outcome = Outcome::unknown;
    std::array<char, 96> reason { };
};

// The actions of the notification on the detail screen, from GitHub Integration section 7 and
// the protocol's ordering rules. Pure logic: the screen feeds it presses, results, whether the
// server is reachable and the time, and shows view(). Times are milliseconds from one clock
// and may wrap around.
class Actions {
public:
    // A first press asks for a second within this long.
    static constexpr uint32_t kConfirmMs = 10'000;
    // A result that hasn't arrived this long after sending can't be confirmed any more.
    static constexpr uint32_t kResultMs = 15'000;

    // Shown when the server can't be reached, or a result never came.
    static constexpr std::string_view kOffline = "Offline";
    static constexpr std::string_view kConfirm = "Press again to confirm";
    static constexpr std::string_view kUnconfirmed = "Couldn't confirm the result";

    enum class Phase : uint8_t {
        // Its label, ready to press.
        ready,
        // Pressed once; a second press within kConfirmMs runs it.
        confirming,
        // Sent; waiting for the result.
        running,
        succeeded,
        // The server said it failed: see retryable().
        failed,
        // No result in time, the connection dropped, or the result made no sense. Pressing
        // again asks about the same attempt, which never runs it twice.
        unconfirmed,
    };

    // What one action's button shows.
    struct View {
        // The button's text: the label, "Press again to confirm", or the running or success text.
        std::string_view text { };
        // Under the button, or empty: why it failed or can't be pressed.
        std::string_view reason { };
        // Can be pressed. Turning skips it otherwise.
        bool available = false;
        // Running: shown busy, and can't be pressed.
        bool busy = false;
    };

    // The notification now on the detail screen, or another one: starts over with its
    // actions, forgetting any attempt for the one before, whose result is then ignored.
    void show(const Notification& notification);
    size_t count() const {
        return count_;
    }
    View view(size_t index) const;
    Phase phase(size_t index) const {
        return slots_[index].phase;
    }
    // The first action that can be pressed, if any.
    std::optional<size_t> first_available() const;

    // Whether the device is paired and connected to the server. Going offline drops a first
    // press, and an action still running can no longer have its result confirmed. True when
    // it changed.
    bool set_online(bool online);

    // A press on an action. Returns what to send when it runs: a new attempt with `fresh`
    // as its ID, or the same attempt again after an unconfirmed one. Nothing when it only
    // asks for confirmation or can't be pressed. Call sent() with how sending went.
    std::optional<ActionRequest> press(size_t index, uint32_t now_ms, const RequestId& fresh);
    // Sending the request from press() failed; it counts as unconfirmed.
    void send_failed();
    // A result from the server. When it belongs to the running attempt, ends it and returns
    // the phase it ended in: succeeded, failed or unconfirmed. Nothing for any other.
    std::optional<Phase> receive(const ActionResult& result);
    // Call every tick. True when something changed: a first press expired, or a result
    // waited too long.
    bool tick(uint32_t now_ms);

private:
    struct Slot {
        Phase phase = Phase::ready;
        // While confirming: what an expired confirmation goes back to.
        Phase before = Phase::ready;
        bool retryable = false;
        // Since the first press, or since sending.
        uint32_t since_ms = 0;
        // The last attempt: replayed after unconfirmed, replaced after a retryable failure.
        RequestId request_id { };
        std::array<char, 96> reason { };
    };

    bool running() const;

    std::array<char, 64> notification_id_ { };
    std::array<Action, 2> actions_ { };
    std::array<Slot, 2> slots_ { };
    size_t count_ = 0;
    bool online_ = false;
};

} // namespace mosaic::features::notifications
