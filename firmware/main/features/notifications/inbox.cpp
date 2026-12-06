#include "inbox.hpp"

namespace mosaic::features::notifications {

Receipt Inbox::accept(const Notification& notification) {
    if (!valid(notification))
        return Receipt::invalid;
    if (holds(notification.id_view()))
        return Receipt::duplicate;
    // Overwriting the oldest drops a waiting one only when every one is waiting.
    if (waiting_ < kCapacity)
        ++waiting_;
    items_[next_] = notification;
    next_ = (next_ + 1) % kCapacity;
    if (count_ < kCapacity)
        ++count_;
    return Receipt::stored;
}

const Notification* Inbox::take() {
    showing_ = waiting_ > 0;
    if (!showing_)
        return nullptr;
    // The oldest waiting one, from the newest.
    const Notification* oldest = &items_[(next_ + kCapacity - waiting_) % kCapacity];
    --waiting_;
    return oldest;
}

bool Inbox::holds(std::string_view id) const {
    for (size_t i = 0; i < count_; ++i)
        if (items_[(next_ + kCapacity - 1 - i) % kCapacity].id_view() == id)
            return true;
    return false;
}

} // namespace mosaic::features::notifications
