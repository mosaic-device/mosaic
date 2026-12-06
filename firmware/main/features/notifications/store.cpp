#include "store.hpp"
#include "inbox.hpp"

#include <mutex>

namespace mosaic::features::notifications::store {
namespace {
    std::mutex s_lock;
    Inbox s_inbox;
} // namespace

Receipt accept(const Notification& notification, bool& first) {
    const std::lock_guard lock(s_lock);
    const bool quiet = !s_inbox.pending();
    const Receipt receipt = s_inbox.accept(notification);
    first = quiet && receipt == Receipt::stored;
    return receipt;
}

size_t waiting() {
    const std::lock_guard lock(s_lock);
    return s_inbox.waiting();
}

bool take(Notification& out) {
    const std::lock_guard lock(s_lock);
    const Notification* oldest = s_inbox.take();
    if (!oldest)
        return false;
    out = *oldest;
    return true;
}

bool pending() {
    const std::lock_guard lock(s_lock);
    return s_inbox.pending();
}

void clear_waiting() {
    const std::lock_guard lock(s_lock);
    s_inbox.clear_waiting();
}

bool latest(Notification& out, uint32_t& arrivals) {
    const std::lock_guard lock(s_lock);
    arrivals = s_inbox.arrivals();
    const Notification* newest = s_inbox.latest();
    if (!newest)
        return false;
    out = *newest;
    return true;
}

} // namespace mosaic::features::notifications::store
