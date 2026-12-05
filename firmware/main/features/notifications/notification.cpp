#include "notification.hpp"

namespace mosaic::features::notifications {
namespace {
    template <size_t N> bool ends_within(const std::array<char, N>& field) {
        for (const char c : field)
            if (c == '\0')
                return true;
        return false;
    }

    bool display_text(const std::array<char, 48>& field) {
        if (field.front() == '\0')
            return false;
        for (const unsigned char c : field) {
            if (c == 0)
                return true;
            if (c < 0x20 || c == 0x7f)
                return false;
        }
        return false;
    }

    bool valid_action(const Action& action) {
        if (action.id.front() == '\0' || !ends_within(action.id))
            return false;
        for (const char c : std::string_view(action.id.data()))
            if (c < '!' || c > '~')
                return false;
        return display_text(action.label) && display_text(action.running_text) && display_text(action.success_text);
    }
} // namespace

bool valid(const Notification& n) {
    if (!ends_within(n.id) || !ends_within(n.source) || !ends_within(n.title) || !ends_within(n.text))
        return false;
    const std::string_view id = n.id_view();
    if (id.empty())
        return false;
    for (const char c : id)
        if (c < 0x20 || c > 0x7E)
            return false;
    if (n.source_view().empty() || n.title_view().empty() || n.occurred_at <= 0 || n.action_count > n.actions.size())
        return false;
    for (size_t i = 0; i < n.action_count; ++i) {
        const auto& action = n.actions[i];
        if (!valid_action(action))
            return false;
        for (size_t j = 0; j < i; ++j)
            if (std::string_view(action.id.data()) == n.actions[j].id.data())
                return false;
    }
    return true;
}

} // namespace mosaic::features::notifications
