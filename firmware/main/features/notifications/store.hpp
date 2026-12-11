#pragma once

#include "actions.hpp"
#include "notification.hpp"

#include <cstddef>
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

// Results of notification actions, from the connection to the detail screen, which matches
// them to what it sent. Holds the last few; a newer one replaces the oldest unread.
void post_result(const ActionResult& result);
// The oldest unread result, if any.
bool take_result(ActionResult& out);
// The last action request the screen sent, so the debug console can answer it.
void note_sent(const ActionRequest& request);
bool last_sent(ActionRequest& out);

} // namespace mosaic::features::notifications::store
