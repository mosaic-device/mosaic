#include "store.hpp"
#include "inbox.hpp"

#include <array>
#include <mutex>

namespace mosaic::features::notifications::store {
namespace {
    std::mutex s_lock;
    Inbox s_inbox;
    // Only one action runs at a time; room for stragglers from earlier ones.
    constexpr size_t kResults = 4;
    std::array<ActionResult, kResults> s_results;
    size_t s_result_count = 0;
    size_t s_result_next = 0;
    ActionRequest s_last_sent;
    bool s_sent = false;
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

void post_result(const ActionResult& result) {
    const std::lock_guard lock(s_lock);
    s_results[s_result_next] = result;
    s_result_next = (s_result_next + 1) % kResults;
    if (s_result_count < kResults)
        ++s_result_count;
}

bool take_result(ActionResult& out) {
    const std::lock_guard lock(s_lock);
    if (s_result_count == 0)
        return false;
    out = s_results[(s_result_next + kResults - s_result_count) % kResults];
    --s_result_count;
    return true;
}

void note_sent(const ActionRequest& request) {
    const std::lock_guard lock(s_lock);
    s_last_sent = request;
    s_sent = true;
}

bool last_sent(ActionRequest& out) {
    const std::lock_guard lock(s_lock);
    out = s_last_sent;
    return s_sent;
}

} // namespace mosaic::features::notifications::store
