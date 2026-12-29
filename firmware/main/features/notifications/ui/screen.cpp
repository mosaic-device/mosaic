#include "screen.hpp"
#include "../actions.hpp"
#include "../flow.hpp"
#include "../store.hpp"
#include "../../../events/bus.hpp"
#include "../../clock/service.hpp"
#include "../../connection/adapters/service.hpp"
#include "../../led_feedback/patterns.hpp"
#include "../../../ui/components/controls.hpp"
#include "../../../ui/motion.hpp"
#include "../../../ui/generated/design_tokens.h"

#include <array>
#include <cstddef>
#include <ctime>
#include <string>

#include "esp_random.h"

#ifdef MOSAIC_CONNECTION_STACK_TRACE
#include "esp_log.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#endif

namespace mosaic::features::notifications {
namespace {
    namespace components = ui::components;
    namespace styles = ui::styles;
    namespace navigation = ui::navigation;

    // The incoming view's title wraps to at most this many lines; the detail shows it all.
    constexpr int kTitleLines = 2;
    constexpr int kTitleWidth = 960;

    Flow s_flow;
    // The shown notification's actions, on its detail view.
    Actions s_actions;
    // The notification on screen, taken off the waiting list: a copy, so the store can keep
    // the next ones meanwhile.
    Notification s_shown;
    std::time_t s_aged_at = -1;
    // How many more the incoming view says are waiting.
    size_t s_more = 0;
    // The screen has come to the front for the notification showing. Until it has, the
    // notification waits, such as behind the pairing confirmation.
    bool s_opened = false;

    struct Incoming {
        lv_obj_t* panel = nullptr;
        lv_obj_t* meta = nullptr;
        lv_obj_t* title = nullptr;
        lv_obj_t* view = nullptr;
        lv_obj_t* more = nullptr;
    } s_incoming;
    struct Detail {
        lv_obj_t* panel = nullptr;
        lv_obj_t* source = nullptr;
        lv_obj_t* age = nullptr;
        lv_obj_t* body = nullptr;
        lv_obj_t* title = nullptr;
        lv_obj_t* text = nullptr;
        lv_obj_t* actions = nullptr;
        // Each action's button, and the reason under it.
        std::array<lv_obj_t*, 2> buttons { };
        std::array<lv_obj_t*, 2> reasons { };
        lv_obj_t* back = nullptr;
    } s_detail;

    // The same blue as the ring and strip for a notification.
    lv_color_t notification_color() {
        const auto& c = led_feedback::kNotificationColor;
        return lv_color_make(c.red, c.green, c.blue);
    }
    lv_obj_t* dot(lv_obj_t* parent) {
        auto* object = lv_obj_create(parent);
        lv_obj_remove_style_all(object);
        lv_obj_set_size(object, TOKEN_SPACE_4, TOKEN_SPACE_4);
        lv_obj_set_style_radius(object, TOKEN_RADIUS_FULL, 0);
        lv_obj_set_style_bg_color(object, notification_color(), 0);
        lv_obj_set_style_bg_opa(object, LV_OPA_COVER, 0);
        return object;
    }
    lv_obj_t* row(lv_obj_t* parent, lv_flex_align_t main) {
        auto* object = lv_obj_create(parent);
        lv_obj_remove_style_all(object);
        lv_obj_set_size(object, LV_SIZE_CONTENT, LV_SIZE_CONTENT);
        lv_obj_set_flex_flow(object, LV_FLEX_FLOW_ROW);
        lv_obj_set_flex_align(object, main, LV_FLEX_ALIGN_CENTER, LV_FLEX_ALIGN_CENTER);
        return object;
    }
    void show(lv_obj_t* object, bool visible) {
        if (visible)
            lv_obj_remove_flag(object, LV_OBJ_FLAG_HIDDEN);
        else
            lv_obj_add_flag(object, LV_OBJ_FLAG_HIDDEN);
    }

    // "GitHub · 2 min ago", or just the source until the clock is synced.
    std::string age_text() {
        std::array<char, clock::kAgoSize> buffer;
        const std::string_view age = clock::ago_text(static_cast<std::time_t>(s_shown.occurred_at), buffer);
        return std::string(age);
    }
    void render_age() {
        const std::string age = age_text();
        std::string meta(s_shown.source_view());
        if (!age.empty())
            meta += " \xC2\xB7 " + age;
        lv_label_set_text(s_incoming.meta, meta.c_str());
        lv_label_set_text(s_detail.age, age.empty() ? "" : ("\xC2\xB7 " + age).c_str());
    }

    // At most kTitleLines lines, ending in "..." if it's longer.
    void fit_title(lv_obj_t* label) {
        const lv_font_t* font = lv_obj_get_style_text_font(label, LV_PART_MAIN);
        const int32_t line = lv_font_get_line_height(font) + lv_obj_get_style_text_line_space(label, LV_PART_MAIN);
        lv_point_t size;
        lv_text_get_size(&size, lv_label_get_text(label), font, lv_obj_get_style_text_letter_space(label, LV_PART_MAIN),
            lv_obj_get_style_text_line_space(label, LV_PART_MAIN), kTitleWidth, LV_TEXT_FLAG_NONE);
        if (size.y > line * kTitleLines) {
            lv_label_set_long_mode(label, LV_LABEL_LONG_MODE_DOTS);
            lv_obj_set_height(label, line * kTitleLines);
        } else {
            lv_label_set_long_mode(label, LV_LABEL_LONG_MODE_WRAP);
            lv_obj_set_height(label, LV_SIZE_CONTENT);
        }
    }

    // "2 more waiting" under the glance, or nothing when this is the last.
    void render_more() {
        s_more = store::waiting();
        const std::string more = s_more == 0 ? "" : std::to_string(s_more) + " more waiting";
        lv_label_set_text(s_incoming.more, more.c_str());
    }

    // The first action that can be pressed, or Back.
    void focus_first() {
        const auto first = s_actions.first_available();
        lv_group_focus_obj(first ? s_detail.buttons[*first] : s_detail.back);
    }
    // Focus left an action only because it couldn't be pressed, such as while it ran.
    bool s_focus_parked = false;
    // Each action as Actions says, with the reason under it. Focus on one that can't be pressed
    // moves to the first that can, or to Back; and returns from Back once one can again, unless
    // the owner has moved it since.
    void render_actions() {
        show(s_detail.actions, s_actions.count() > 0);
        for (size_t i = 0; i < s_detail.buttons.size(); ++i) {
            auto* button = s_detail.buttons[i];
            show(button, i < s_actions.count());
            if (i >= s_actions.count()) {
                show(s_detail.reasons[i], false);
                continue;
            }
            const Actions::View view = s_actions.view(i);
            lv_label_set_text(lv_obj_get_child(button, 0), std::string(view.text).c_str());
            const bool focused = lv_obj_has_state(button, LV_STATE_FOCUSED);
            components::render(button, { .focused = focused, .disabled = !view.available, .busy = view.busy });
            lv_label_set_text(s_detail.reasons[i], std::string(view.reason).c_str());
            show(s_detail.reasons[i], !view.reason.empty());
        }
        lv_group_t* group = lv_obj_get_group(s_detail.back);
        lv_obj_t* focused = group ? lv_group_get_focused(group) : nullptr;
        if (focused != s_detail.back)
            s_focus_parked = false;
        if (focused && lv_obj_has_state(focused, LV_STATE_DISABLED)) {
            focus_first();
            s_focus_parked = !s_actions.first_available();
        } else if (s_focus_parked && s_actions.first_available()) {
            focus_first();
            s_focus_parked = false;
        }
    }

    void render() {
        const Flow::View view = s_flow.view();
        show(s_incoming.panel, view == Flow::View::incoming);
        show(s_detail.panel, view == Flow::View::detail);
        lv_label_set_text(s_incoming.title, std::string(s_shown.title_view()).c_str());
        fit_title(s_incoming.title);
        lv_label_set_text(s_detail.source, std::string(s_shown.source_view()).c_str());
        lv_label_set_text(s_detail.title, std::string(s_shown.title_view()).c_str());
        lv_label_set_text(s_detail.text, std::string(s_shown.text_view()).c_str());
        show(s_detail.text, !s_shown.text_view().empty());
        render_age();
        render_more();
        s_aged_at = std::time(nullptr);
        s_actions.set_online(events::status() == events::Status::connected);
        render_actions();
        // Each view starts on its first control: View, or the first action that can be
        // pressed, or Back. The detail still opens at the top.
        s_focus_parked = false;
        if (view == Flow::View::detail)
            focus_first();
        else
            lv_group_focus_obj(s_incoming.view);
        lv_obj_scroll_to_y(s_detail.body, 0, LV_ANIM_OFF);
#ifdef MOSAIC_CONNECTION_STACK_TRACE
        ESP_LOGI("notification", "UI task stack watermark after %s notification render: %u bytes",
            view == Flow::View::detail ? "detail" : "incoming",
            static_cast<unsigned>(uxTaskGetStackHighWaterMark(nullptr)));
#endif
    }

    // The one showing is done. The next one waiting opens in its place; after the last, the
    // screen returns to Home, and the ring, which follows the store, to normal.
    // Takes the next waiting notification to show, with its actions.
    bool take_next() {
        if (!store::take(s_shown))
            return false;
        s_actions.show(s_shown);
        return true;
    }

    void finish() {
        const bool next = take_next();
        const bool in_front = navigation::active() == navigation::Screen::notification;
        if (s_flow.finish(lv_tick_get(), next)) {
            render();
            if (in_front)
                ui::motion::enter(s_incoming.panel, ui::motion::From::below);
            // Left another way, such as setup taking over: open again for the next one.
            s_opened = in_front || navigation::open(navigation::Screen::notification);
            return;
        }
        if (in_front)
            navigation::back();
    }
    void on_view(components::Request, void*) {
        if (s_flow.open_detail()) {
            render();
            ui::motion::enter(s_detail.panel, ui::motion::From::right);
        }
    }
    // A press on an action; its index is the context. Running it sends the request to the server.
    void on_action(components::Request, void* context) {
        std::array<uint8_t, 16> random;
        esp_fill_random(random.data(), random.size());
        const auto request
            = s_actions.press(reinterpret_cast<uintptr_t>(context), lv_tick_get(), make_request_id(random));
        if (request) {
            if (connection::adapters::service::send_action(*request))
                store::note_sent(*request);
            else
                s_actions.send_failed();
        }
        render_actions();
    }
    void on_close(components::Request, void*) {
        finish();
    }
    // The encoder's Back does what the Back and Not now buttons do.
    void on_back(void*) {
        if (s_flow.view() != Flow::View::none)
            finish();
        else
            navigation::back();
    }

    void create_incoming(lv_obj_t* container) {
        // A centered glance: where it's from, what happened, and the two choices.
        auto* panel = lv_obj_create(container);
        lv_obj_remove_style_all(panel);
        lv_obj_set_size(panel, lv_pct(100), lv_pct(100));
        lv_obj_set_flex_flow(panel, LV_FLEX_FLOW_COLUMN);
        lv_obj_set_flex_align(panel, LV_FLEX_ALIGN_CENTER, LV_FLEX_ALIGN_CENTER, LV_FLEX_ALIGN_CENTER);
        lv_obj_set_style_pad_row(panel, TOKEN_SPACE_6, 0);
        auto* meta_row = row(panel, LV_FLEX_ALIGN_CENTER);
        lv_obj_set_style_pad_column(meta_row, TOKEN_SPACE_3, 0);
        dot(meta_row);
        auto* meta = components::text(meta_row, "", styles::Text::body, true);
        lv_obj_set_width(meta, LV_SIZE_CONTENT);
        auto* title = components::text(panel, "", styles::Text::title);
        lv_obj_set_width(title, kTitleWidth);
        lv_obj_set_style_text_align(title, LV_TEXT_ALIGN_CENTER, 0);
        auto* buttons = row(panel, LV_FLEX_ALIGN_CENTER);
        lv_obj_set_style_pad_column(buttons, TOKEN_FIRMWARE_SPACE_CONTROL, 0);
        lv_obj_set_style_margin_top(buttons, TOKEN_SPACE_6, 0);
        components::allow_focus_overflow(buttons);
        auto* view = components::button(buttons, "View", styles::Control::primary, { .callback = on_view });
        auto* not_now = components::button(buttons, "Not now", styles::Control::secondary, { .callback = on_close });
        for (auto* button : { view, not_now }) {
            lv_obj_set_width(button, LV_SIZE_CONTENT);
            lv_obj_set_style_min_width(button, 240, 0);
            lv_obj_set_style_pad_hor(button, TOKEN_SPACE_10, 0);
            auto* label = lv_obj_get_child(button, 0);
            lv_obj_set_width(label, LV_SIZE_CONTENT);
            lv_obj_center(label);
        }
        // Pinned to the bottom, out of the glance's layout, so the glance stays centered and
        // never moves when the count appears.
        auto* more = components::text(panel, "", styles::Text::body, true);
        lv_obj_add_flag(more, LV_OBJ_FLAG_IGNORE_LAYOUT);
        lv_obj_set_width(more, LV_SIZE_CONTENT);
        lv_obj_align(more, LV_ALIGN_BOTTOM_MID, 0, -TOKEN_SPACE_12);
        s_incoming = { .panel = panel, .meta = meta, .title = title, .view = view, .more = more };
    }

    void create_detail(lv_obj_t* container) {
        // Like Settings: where it's from in the header, Back on the right, then everything.
        auto* panel = lv_obj_create(container);
        lv_obj_remove_style_all(panel);
        lv_obj_set_size(panel, lv_pct(100), lv_pct(100));
        lv_obj_set_flex_flow(panel, LV_FLEX_FLOW_COLUMN);
        auto* page = components::page(panel);
        // An empty title, hidden below: the source and its age take its place.
        auto* header = components::header(page, "");
        lv_obj_add_flag(lv_obj_get_child(header, 0), LV_OBJ_FLAG_HIDDEN);
        auto* meta = row(header, LV_FLEX_ALIGN_START);
        lv_obj_move_to_index(meta, 0);
        lv_obj_set_style_pad_column(meta, TOKEN_SPACE_3, 0);
        dot(meta);
        auto* source = components::text(meta, "", styles::Text::body);
        lv_obj_set_width(source, LV_SIZE_CONTENT);
        auto* age = components::text(meta, "", styles::Text::body, true);
        lv_obj_set_width(age, LV_SIZE_CONTENT);
        auto* body = components::fill(page);
        lv_obj_set_style_pad_row(body, TOKEN_SPACE_6, 0);
        lv_obj_set_style_pad_top(body, TOKEN_SPACE_4, 0);
        lv_obj_add_flag(body, LV_OBJ_FLAG_SCROLLABLE);
        lv_obj_set_scrollbar_mode(body, LV_SCROLLBAR_MODE_OFF);
        auto* title = components::text(body, "", styles::Text::heading);
        lv_obj_set_width(title, lv_pct(75));
        auto* text = components::text(body, "", styles::Text::body);
        lv_obj_set_width(text, lv_pct(75));
        // The actions follow the text, each with room for why it failed or can't be pressed.
        auto* actions = row(body, LV_FLEX_ALIGN_START);
        lv_obj_set_flex_align(actions, LV_FLEX_ALIGN_START, LV_FLEX_ALIGN_START, LV_FLEX_ALIGN_START);
        lv_obj_set_style_pad_column(actions, TOKEN_FIRMWARE_SPACE_CONTROL, 0);
        lv_obj_set_style_margin_top(actions, TOKEN_SPACE_4, 0);
        components::allow_focus_overflow(actions);
        Detail detail {
            .panel = panel, .source = source, .age = age, .body = body, .title = title, .text = text, .actions = actions
        };
        for (size_t i = 0; i < detail.buttons.size(); ++i) {
            auto* cell = lv_obj_create(actions);
            lv_obj_remove_style_all(cell);
            lv_obj_set_size(cell, LV_SIZE_CONTENT, LV_SIZE_CONTENT);
            lv_obj_set_flex_flow(cell, LV_FLEX_FLOW_COLUMN);
            lv_obj_set_style_pad_row(cell, TOKEN_SPACE_3, 0);
            components::allow_focus_overflow(cell);
            auto* button = components::button(cell, "", i == 0 ? styles::Control::primary : styles::Control::secondary,
                { .callback = on_action, .context = reinterpret_cast<void*>(static_cast<uintptr_t>(i)) });
            lv_obj_set_width(button, LV_SIZE_CONTENT);
            lv_obj_set_style_min_width(button, 240, 0);
            lv_obj_set_style_pad_hor(button, TOKEN_SPACE_10, 0);
            auto* label = lv_obj_get_child(button, 0);
            lv_obj_set_width(label, LV_SIZE_CONTENT);
            lv_obj_center(label);
            auto* reason = components::text(cell, "", styles::Text::body, true);
            lv_obj_set_width(reason, LV_SIZE_CONTENT);
            lv_obj_set_style_max_width(reason, 480, 0);
            detail.buttons[i] = button;
            detail.reasons[i] = reason;
        }
        // Created last, so focus reaches it after the actions.
        detail.back = components::back_button(header, { .callback = on_close });
        s_detail = detail;
    }

    bool create(lv_obj_t* container, void*) {
        // Both views sit inside the screen's container, which has to let Back's focus ring
        // reach into the screen margin, as a page does.
        components::allow_focus_overflow(container);
        // An arriving view starts partly outside it.
        lv_obj_remove_flag(container, LV_OBJ_FLAG_SCROLLABLE);
        create_incoming(container);
        create_detail(container);
        show(s_incoming.panel, false);
        show(s_detail.panel, false);
        return s_incoming.view && s_detail.back;
    }

    // Every UI tick.
    void update(void*) {
        const uint32_t now = lv_tick_get();
        // Unpaired: what is waiting came for the old pairing. Setup takes over the screen, which
        // finishes the one showing.
        if (!events::paired() && store::waiting() > 0)
            store::clear_waiting();
        if (s_flow.view() != Flow::View::none && navigation::active() != navigation::Screen::notification) {
            // Left another way, such as setup taking over; or still waiting to open,
            // which works once Home or Settings shows.
            if (s_opened)
                finish();
            else
                s_opened = navigation::open(navigation::Screen::notification);
        }
        // An untouched notification finishes, even one that never got to open.
        if (s_flow.timed_out(now))
            finish();
        // Nothing showing: the one that has waited longest opens.
        if (s_flow.start(now, store::waiting() > 0)) {
            if (take_next()) {
                render();
                s_opened = navigation::open(navigation::Screen::notification);
            } else {
                // Cleared in the meantime, by unpairing.
                s_flow.finish(now, false);
            }
        }
        // Results come whatever is showing; only the running attempt's counts.
        bool changed = false;
        ActionResult result;
        while (store::take_result(result)) {
            if (s_flow.view() == Flow::View::none)
                continue;
            const auto ended = s_actions.receive(result);
            changed |= ended.has_value();
            if (ended == Actions::Phase::succeeded)
                events::post_action_succeeded();
        }
        if (s_flow.view() != Flow::View::none) {
            changed |= s_actions.set_online(events::status() == events::Status::connected);
            changed |= s_actions.tick(now);
        }
        if (changed && s_flow.view() == Flow::View::detail)
            render_actions();
        // Count ones that arrive while it's showing.
        if (s_flow.view() == Flow::View::incoming && store::waiting() != s_more)
            render_more();
        // Keep "2 min ago" current while it's showing.
        if (s_flow.view() != Flow::View::none && std::time(nullptr) != s_aged_at) {
            s_aged_at = std::time(nullptr);
            render_age();
        }
    }
} // namespace

ui::navigation::Page page() {
    return { .create = create, .update = update, .back = on_back, .context = nullptr };
}
} // namespace mosaic::features::notifications
