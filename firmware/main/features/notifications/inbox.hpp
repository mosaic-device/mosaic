#pragma once

#include "notification.hpp"

#include <array>
#include <cstddef>

namespace mosaic::features::notifications {

// The most recent notifications, in RAM: enough to tell a resend from a new one and to show
// each one in turn. A new one waits until it is taken to show, oldest first. Not kept across a
// restart. Not thread-safe; the store adapter guards it.
class Inbox {
public:
    static constexpr size_t kCapacity = 16;

    // Checks and keeps a notification, waiting. The oldest one makes room once the inbox is
    // full; ones already taken always go first, as they are the oldest, so a waiting one is
    // dropped only when all of them are waiting.
    Receipt accept(const Notification& notification);
    // How many are waiting their turn.
    size_t waiting() const {
        return waiting_;
    }
    // Takes the one that has waited longest off the list, to show it in place of the one
    // shown before. Null when none is waiting: nothing is showing any more. Valid until the
    // next accept().
    const Notification* take();
    // One is showing or waiting: the owner hasn't dealt with every one yet.
    bool pending() const {
        return showing_ || waiting_ > 0;
    }
    // Nothing waits any more, such as when the device is unpaired. They are still known, so a
    // resend is still a duplicate.
    void clear_waiting() {
        waiting_ = 0;
    }

private:
    bool holds(std::string_view id) const;

    std::array<Notification, kCapacity> items_ { };
    size_t count_ = 0;
    // Each one is taken oldest first and arrives as the newest, so the waiting ones are
    // always the newest this many.
    size_t waiting_ = 0;
    // Where the next one goes; the newest is just before it.
    size_t next_ = 0;
    bool showing_ = false;
};

} // namespace mosaic::features::notifications
