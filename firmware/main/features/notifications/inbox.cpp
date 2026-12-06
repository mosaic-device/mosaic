#include "inbox.hpp"

namespace mosaic::features::notifications {

Receipt Inbox::accept(const Notification& notification) {
    if (!valid(notification))
        return Receipt::invalid;
    if (holds(notification.id_view()))
        return Receipt::duplicate;
    items_[next_] = notification;
    waiting_[next_] = true;
    next_ = (next_ + 1) % kCapacity;
    if (count_ < kCapacity)
        ++count_;
    ++arrivals_;
    return Receipt::stored;
}

const Notification* Inbox::latest() const {
    if (count_ == 0)
        return nullptr;
    return &items_[(next_ + kCapacity - 1) % kCapacity];
}

size_t Inbox::waiting() const {
    size_t total = 0;
    for (size_t age = 0; age < count_; ++age)
        total += waiting_[slot(age)] ? 1 : 0;
    return total;
}

const Notification* Inbox::take() {
    for (size_t age = 0; age < count_; ++age) {
        const size_t at = slot(age);
        if (waiting_[at]) {
            waiting_[at] = false;
            showing_ = true;
            return &items_[at];
        }
    }
    showing_ = false;
    return nullptr;
}

void Inbox::clear_waiting() {
    waiting_ = { };
}

bool Inbox::holds(std::string_view id) const {
    for (size_t i = 0; i < count_; ++i)
        if (items_[(next_ + kCapacity - 1 - i) % kCapacity].id_view() == id)
            return true;
    return false;
}

} // namespace mosaic::features::notifications
