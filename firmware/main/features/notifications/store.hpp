#pragma once

#include "notification.hpp"

#include <cstddef>
#include <cstdint>
#include <string_view>

// The device's notifications: one inbox shared by the connection, which adds to it, and the
// screens, which show the waiting ones in turn. Any task.
namespace mosaic::features::notifications::store {

// Checks and keeps a notification; see Inbox::accept(). `first` says whether a stored one
// arrived with none showing or waiting, so it starts a new run rather than joining one. The
// caller confirms it to the server and then announces a stored one with
// events::post_notification(first).
Receipt accept(const Notification& notification, bool& first);

// How many are waiting their turn; see Inbox::waiting().
size_t waiting();
// Takes the one that has waited longest off the list and copies it to `out`, to show it in
// place of the one shown before. False when none is waiting: nothing is showing any more.
bool take(Notification& out);
// One is showing or waiting; see Inbox::pending().
bool pending();
// See Inbox::clear_waiting().
void clear_waiting();

// Copies the newest notification to `out`. False when none has arrived. `arrivals` counts
// every one stored, so a reader can tell when a new one came in.
bool latest(Notification& out, uint32_t& arrivals);

} // namespace mosaic::features::notifications::store
