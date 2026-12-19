#include "../commands.hpp"

#include "../../../events/bus.hpp"
#include "../../notifications/inbox.hpp"
#include "../../notifications/store.hpp"
#include "../../settings/service.hpp"

#include <cassert>
#include <cstring>
#include <optional>
#include <string>
#include <vector>

namespace events = mosaic::events;
namespace settings = mosaic::features::settings;
using mosaic::features::debug_triggers::Command;
using mosaic::features::debug_triggers::execute;

namespace {
std::optional<events::Status> posted_status;
int notifications = 0;
int first_notifications = 0;
esp_err_t post_result = ESP_OK;
settings::Settings saved;
int saves = 0;

int run(const char* line) {
    std::string copy = line;
    return execute(copy.data());
}
void reset() {
    posted_status.reset();
    notifications = 0;
    first_notifications = 0;
    post_result = ESP_OK;
    saved = { };
    saves = 0;
}
}

namespace mosaic::events {
esp_err_t set_status(Status status) {
    posted_status = status;
    return post_result;
}
esp_err_t post_notification(bool first) {
    ++notifications;
    first_notifications += first ? 1 : 0;
    return post_result;
}
}
namespace mosaic::features::settings {
Settings current() {
    return saved;
}
void set(const Settings& settings) {
    saved = settings;
    ++saves;
}
}

namespace stored = mosaic::features::notifications;

int main() {
    // Triggers publish through the bus like the server connection will.
    reset();
    assert(run("trigger notification") == 0 && notifications == 1);
    // A sample is stored first, so the screen has something to show; each is new.
    {
        stored::Notification shown;
        assert(stored::store::waiting() == 1 && first_notifications == 1);
        // The second joins the first, which is still waiting.
        assert(run("trigger notification") == 0 && notifications == 2 && first_notifications == 1);
        assert(stored::store::take(shown) && shown.title_view() == "Sample notification");
        assert(shown.id_view() == "debug-1");
        assert(stored::store::take(shown) && shown.id_view() == "debug-2");
        assert(!stored::store::take(shown));
    }

    // A burst sends several at once, numbered, chiming for the first only.
    reset();
    {
        stored::Notification shown;
        assert(run("trigger burst") == 0 && notifications == 5 && first_notifications == 1);
        for (int i = 1; i <= 5; ++i)
            assert(stored::store::take(shown) && shown.title_view() == "Sample " + std::to_string(i) + " of 5");
        assert(!stored::store::take(shown));
        assert(run("trigger burst 2") == 0 && notifications == 7 && first_notifications == 2);
        stored::store::clear_waiting();
        stored::store::take(shown);
        // More than the device keeps: the oldest are dropped.
        reset();
        assert(run("trigger burst 20") == 0 && notifications == 20);
        assert(stored::store::waiting() == stored::Inbox::kCapacity);
        assert(stored::store::take(shown) && shown.title_view() == "Sample 5 of 20");
        stored::store::clear_waiting();
        stored::store::take(shown);
        reset();
        for (const char* bad : { "trigger burst 0", "trigger burst 33", "trigger burst x", "trigger burst 2 3" })
            assert(run(bad) == 1);
        assert(notifications == 0 && stored::store::waiting() == 0);
    }
    // A sample with an action, answered as the server would.
    reset();
    {
        stored::Notification shown;
        assert(run("trigger result succeeded") == 1);
        assert(run("trigger action") == 0 && notifications == 1);
        assert(stored::store::take(shown) && shown.action_count == 1);
        assert(shown.id_view().starts_with(mosaic::features::debug_triggers::kSamplePrefix));
        assert(std::string(shown.actions[0].label.data()) == "Approve" && shown.actions[0].requires_confirmation);
        stored::ActionRequest sent;
        sent.notification_id = shown.id;
        sent.action_id = shown.actions[0].id;
        stored::copy_text(sent.request_id, "0123456789abcdef0123456789abcdef");
        stored::store::note_sent(sent);
        const std::pair<const char*, stored::Outcome> outcomes[] = {
            { "succeeded", stored::Outcome::succeeded },
            { "retryable", stored::Outcome::failed_retryable },
            { "final", stored::Outcome::failed_final },
            { "unknown", stored::Outcome::unknown },
        };
        for (const auto& [word, outcome] : outcomes) {
            assert(run((std::string("trigger result ") + word).c_str()) == 0);
            stored::ActionResult result;
            assert(stored::store::take_result(result) && result.outcome == outcome);
            assert(result.request_id == sent.request_id && result.notification_id == sent.notification_id);
            // Failures carry a reason, as the server's do.
            assert((result.reason[0] != '\0')
                == (outcome == stored::Outcome::failed_retryable || outcome == stored::Outcome::failed_final));
        }
        assert(run("trigger result maybe") == 1);
        stored::ActionResult none;
        assert(!stored::store::take_result(none));
        stored::store::take(shown);
    }
    assert(run("  trigger\tconnected\r\n") == 0 && posted_status == events::Status::connected);
    assert(run("trigger error") == 0 && posted_status == events::Status::error);
    reset();
    assert(run("trigger") == 1 && run("trigger loud") == 1 && run("trigger connected now") == 1);
    assert(!posted_status && notifications == 0);
    post_result = ESP_FAIL;
    assert(run("trigger notification") == 1);

    // Volume accepts the settings range only, and works while muted.
    reset();
    saved.muted = true;
    assert(run("volume 55") == 0 && saved.volume == 55 && saved.muted && saves == 1);
    assert(run("volume") == 0 && saves == 1);
    const auto minimum = std::to_string(settings::kVolumeMin);
    assert(run(("volume " + minimum).c_str()) == 0 && saved.volume == settings::kVolumeMin);
    for (const char* bad : { "volume 101", "volume 9", "volume 5x", "volume -", "volume 1 2" })
        assert(run(bad) == 1);
    assert(saved.volume == settings::kVolumeMin && saves == 2);

    reset();
    assert(run("mute on") == 0 && saved.muted && run("mute off") == 0 && !saved.muted && saves == 2);
    assert(run("mute") == 0 && run("mute maybe") == 1 && saves == 2);

    // Empty lines do nothing; unknown commands list what exists.
    reset();
    assert(run("") == 0 && run(" \t\n") == 0);
    assert(run("reboot") == 1 && saves == 0 && !posted_status);

    // Any command table works, so other consoles can add their own.
    static int seen_argc = 0;
    static std::string seen_last;
    const Command extra[] = { { "echo", "Echo", "<words>", [](int argc, char** argv) {
                                   seen_argc = argc;
                                   seen_last = argv[argc - 1];
                                   return 7;
                               } } };
    std::string line = "echo a b c d e f g h i j";
    assert(execute(line.data(), extra) == 7 && seen_argc == 8 && seen_last == "g");
}
