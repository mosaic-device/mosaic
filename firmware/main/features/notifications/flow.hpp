#pragma once

#include <cstdint>

namespace mosaic::features::notifications {

// What the notification screen shows, from the State Map: a waiting notification opens the
// incoming view once nothing else is showing; View opens its detail; Not now, Back and a
// timeout finish it, and the next one waiting opens in its place. Times are milliseconds
// from one clock and may wrap around.
class Flow {
public:
    // The incoming view finishes by itself after this long untouched.
    static constexpr uint32_t kIncomingMs = 30'000;

    enum class View : uint8_t { none, incoming, detail };

    View view() const {
        return view_;
    }
    // Call every tick. True when nothing was showing and one is waiting: take it and show it
    // on the incoming view. A new one never replaces what is open; it waits its turn.
    bool start(uint32_t now_ms, bool waiting) {
        if (view_ != View::none || !waiting)
            return false;
        show(now_ms);
        return true;
    }
    // View: the incoming notification's detail. False anywhere else.
    bool open_detail() {
        if (view_ != View::incoming)
            return false;
        view_ = View::detail;
        return true;
    }
    // Call every tick. True once the incoming view has waited kIncomingMs: finish it. The
    // detail view stays until the owner leaves it.
    bool timed_out(uint32_t now_ms) const {
        return view_ == View::incoming && now_ms - since_ms_ >= kIncomingMs;
    }
    // The one showing is done: Not now, Back, a timeout, or leaving the screen another way.
    // `next` is whether another was waiting and has been taken to show. True when it shows on
    // the incoming view, with its own full time; false when the last is done and the screen
    // closes.
    bool finish(uint32_t now_ms, bool next) {
        if (view_ == View::none)
            return false;
        if (!next) {
            view_ = View::none;
            return false;
        }
        show(now_ms);
        return true;
    }

private:
    void show(uint32_t now_ms) {
        view_ = View::incoming;
        since_ms_ = now_ms;
    }

    View view_ = View::none;
    uint32_t since_ms_ = 0;
};

} // namespace mosaic::features::notifications
