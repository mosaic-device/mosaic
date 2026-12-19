#include "actions.hpp"

namespace mosaic::features::notifications {
namespace {
    template <size_t N> std::string_view text_of(const std::array<char, N>& field) {
        size_t length = 0;
        while (length < N && field[length] != '\0')
            ++length;
        return { field.data(), length };
    }

    // A failure's reason: 1-95 bytes of UTF-8 with no ASCII controls, ending within its array.
    bool valid_reason(const std::array<char, 96>& reason) {
        if (reason.front() == '\0')
            return false;
        for (const unsigned char c : reason) {
            if (c == 0)
                return true;
            if (c < 0x20 || c == 0x7f)
                return false;
        }
        return false;
    }
} // namespace

RequestId make_request_id(std::span<const uint8_t, 16> random) {
    constexpr char kDigits[] = "0123456789abcdef";
    RequestId id { };
    for (size_t i = 0; i < random.size(); ++i) {
        id[i * 2] = kDigits[random[i] >> 4];
        id[i * 2 + 1] = kDigits[random[i] & 0x0f];
    }
    return id;
}

void Actions::show(const Notification& notification) {
    notification_id_ = notification.id;
    actions_ = notification.actions;
    count_ = notification.action_count < actions_.size() ? notification.action_count : actions_.size();
    slots_ = { };
}

Actions::View Actions::view(size_t index) const {
    const Slot& slot = slots_[index];
    const Action& action = actions_[index];
    const std::string_view label = text_of(action.label);
    switch (slot.phase) {
    case Phase::succeeded:
        return { .text = text_of(action.success_text) };
    case Phase::running:
        return { .text = text_of(action.running_text), .busy = true };
    case Phase::failed:
        if (!slot.retryable)
            return { .text = label, .reason = text_of(slot.reason) };
        break;
    case Phase::ready:
    case Phase::confirming:
    case Phase::unconfirmed:
        break;
    }
    // Everything left could be pressed, server and other actions permitting.
    if (!online_)
        return { .text = label, .reason = kOffline };
    const std::string_view reason = slot.phase == Phase::failed ? text_of(slot.reason)
        : slot.phase == Phase::unconfirmed                      ? kUnconfirmed
                                                                : std::string_view { };
    // One action at a time per notification.
    if (running())
        return { .text = label, .reason = reason };
    if (slot.phase == Phase::confirming)
        return { .text = kConfirm, .available = true };
    return { .text = label, .reason = reason, .available = true };
}

std::optional<size_t> Actions::first_available() const {
    for (size_t i = 0; i < count_; ++i)
        if (view(i).available)
            return i;
    return std::nullopt;
}

bool Actions::set_online(bool online) {
    if (online == online_)
        return false;
    online_ = online;
    if (online)
        return true;
    for (size_t i = 0; i < count_; ++i) {
        Slot& slot = slots_[i];
        if (slot.phase == Phase::confirming)
            slot.phase = slot.before;
        else if (slot.phase == Phase::running)
            slot.phase = Phase::unconfirmed;
    }
    return true;
}

std::optional<ActionRequest> Actions::press(size_t index, uint32_t now_ms, const RequestId& fresh) {
    if (index >= count_ || !view(index).available)
        return std::nullopt;
    Slot& slot = slots_[index];
    const Action& action = actions_[index];
    if (action.requires_confirmation && slot.phase != Phase::confirming) {
        // Kept, with its reason, for a confirmation that expires.
        slot.before = slot.phase;
        slot.phase = Phase::confirming;
        slot.since_ms = now_ms;
        return std::nullopt;
    }
    // A new attempt, unless the last one was never confirmed: then the same one again, which
    // the server joins or answers from its record.
    const Phase from = slot.phase == Phase::confirming ? slot.before : slot.phase;
    if (from != Phase::unconfirmed)
        slot.request_id = fresh;
    // Only one runs at a time, so another's first press lapses.
    for (size_t i = 0; i < count_; ++i)
        if (i != index && slots_[i].phase == Phase::confirming)
            slots_[i].phase = slots_[i].before;
    slot.phase = Phase::running;
    slot.since_ms = now_ms;
    slot.reason = { };
    slot.retryable = false;
    ActionRequest request;
    request.notification_id = notification_id_;
    request.action_id = action.id;
    request.request_id = slot.request_id;
    return request;
}

void Actions::send_failed() {
    for (size_t i = 0; i < count_; ++i)
        if (slots_[i].phase == Phase::running)
            slots_[i].phase = Phase::unconfirmed;
}

std::optional<Actions::Phase> Actions::receive(const ActionResult& result) {
    if (text_of(result.notification_id) != text_of(notification_id_))
        return std::nullopt;
    for (size_t i = 0; i < count_; ++i) {
        Slot& slot = slots_[i];
        if (slot.phase != Phase::running || text_of(result.action_id) != text_of(actions_[i].id)
            || text_of(result.request_id) != text_of(slot.request_id))
            continue;
        Outcome outcome = result.outcome;
        if ((outcome == Outcome::failed_retryable || outcome == Outcome::failed_final) && !valid_reason(result.reason))
            outcome = Outcome::unknown;
        switch (outcome) {
        case Outcome::succeeded:
            slot.phase = Phase::succeeded;
            break;
        case Outcome::failed_retryable:
        case Outcome::failed_final:
            slot.phase = Phase::failed;
            slot.retryable = outcome == Outcome::failed_retryable;
            slot.reason = result.reason;
            break;
        case Outcome::unknown:
            slot.phase = Phase::unconfirmed;
            break;
        }
        return slot.phase;
    }
    return std::nullopt;
}

bool Actions::tick(uint32_t now_ms) {
    bool changed = false;
    for (size_t i = 0; i < count_; ++i) {
        Slot& slot = slots_[i];
        if (slot.phase == Phase::confirming && now_ms - slot.since_ms >= kConfirmMs) {
            slot.phase = slot.before;
            changed = true;
        } else if (slot.phase == Phase::running && now_ms - slot.since_ms >= kResultMs) {
            slot.phase = Phase::unconfirmed;
            changed = true;
        }
    }
    return changed;
}

bool Actions::running() const {
    for (size_t i = 0; i < count_; ++i)
        if (slots_[i].phase == Phase::running)
            return true;
    return false;
}

} // namespace mosaic::features::notifications
