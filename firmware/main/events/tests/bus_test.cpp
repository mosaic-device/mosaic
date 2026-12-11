// Exercises the bus wrapper against a synchronous esp_event fake. The bus is process-global,
// so this runs one ordered scenario.
#include "../bus.hpp"

#include "freertos/semphr.h"

#include <cassert>
#include <vector>

using namespace mosaic::events;

namespace {
struct Recorder {
    std::vector<Status> statuses;
    int notifications = 0;
    int first = 0;
    int actions = 0;
    bool status_matched_data = true;
};

void on_event(void* arg, esp_event_base_t base, int32_t id, void* data) {
    auto* recorder = static_cast<Recorder*>(arg);
    assert(base == MOSAIC_EVENT);
    if (id == MOSAIC_EVENT_STATUS_CHANGED) {
        const Status posted = *static_cast<Status*>(data);
        recorder->statuses.push_back(posted);
        recorder->status_matched_data &= status() == posted;
    } else if (id == MOSAIC_EVENT_ACTION_SUCCEEDED) {
        ++recorder->actions;
    } else {
        assert(id == MOSAIC_EVENT_NOTIFICATION_RECEIVED && data != nullptr);
        ++recorder->notifications;
        recorder->first += *static_cast<bool*>(data) ? 1 : 0;
    }
}
} // namespace

int main() {
    Recorder all, notifications;

    // Nothing works before the loop exists.
    assert(subscribe(ESP_EVENT_ANY_ID, on_event, &all, nullptr) == ESP_ERR_INVALID_STATE);
    assert(set_status(Status::connected) == ESP_ERR_INVALID_STATE);
    assert(post_action_succeeded() == ESP_ERR_INVALID_STATE);
    assert(post_notification(true) == ESP_ERR_INVALID_STATE);
    assert(status() == Status::disconnected && fake_posts == 0);

    // A saved pairing holds before anything is posted; a status that unpairs clears it.
    restore_paired(true);
    assert(paired() && fake_posts == 0);
    restore_paired(false);

    // The pairing code is shared as it was set, and cleared with an empty one.
    assert(pairing_code().empty());
    const PairingCode code = make_pairing_code("K7QM3XPA", 600, 5'000);
    set_pairing_code(code);
    assert(pairing_code() == code && pairing_code().view() == "K7QM3XPA");
    assert(pairing_code().expires_at_ms == 605'000);
    set_pairing_code({ });
    assert(pairing_code().empty());
    // Only an eight-character code is kept.
    assert(make_pairing_code("K7QM", 600, 0).empty());
    assert(make_pairing_code("K7QM3XPA9", 600, 0).empty());

    // Failed starts clean up and can be retried.
    fake_semaphore_create_fails = true;
    assert(start() == ESP_ERR_NO_MEM);
    fake_semaphore_create_fails = false;
    fake_loop_create_result = ESP_FAIL;
    assert(start() == ESP_FAIL);
    fake_loop_create_result = ESP_OK;
    assert(start() == ESP_OK);
    assert(start() == ESP_OK);
    assert(fake_loops_created == 1);

    assert(subscribe(ESP_EVENT_ANY_ID, on_event, &all, nullptr) == ESP_OK);
    assert(subscribe(MOSAIC_EVENT_NOTIFICATION_RECEIVED, on_event, &notifications, nullptr) == ESP_OK);

    // Unchanged status is not posted.
    assert(set_status(Status::disconnected) == ESP_OK);
    assert(fake_posts == 0);

    // Changes are posted in order, and status() already reflects them in handlers.
    assert(!paired());
    assert(set_status(Status::pairing) == ESP_OK);
    assert(!paired());
    assert(set_status(Status::connected) == ESP_OK);
    assert(paired());
    assert(set_status(Status::connected) == ESP_OK);
    assert((all.statuses == std::vector { Status::pairing, Status::connected }));
    assert(all.status_matched_data);
    assert(notifications.statuses.empty());

    // A failed post leaves the old status, so retrying the same status posts again.
    fake_post_result = ESP_ERR_TIMEOUT;
    assert(set_status(Status::error) == ESP_ERR_TIMEOUT);
    assert(status() == Status::connected && paired());
    assert(post_notification(true) == ESP_ERR_TIMEOUT);
    fake_post_result = ESP_OK;
    assert(set_status(Status::error) == ESP_OK);
    assert(all.statuses.back() == Status::error && status() == Status::error);
    // An error after connecting keeps the device paired; unpairing does not.
    assert(paired());
    assert(set_status(Status::disconnected) == ESP_OK && !paired());

    // Every notification is posted, saying whether it was the first.
    for (int i = 0; i < 3; ++i)
        assert(post_notification(i == 0) == ESP_OK);
    assert(all.notifications == 3 && notifications.notifications == 3);
    assert(all.first == 1 && notifications.first == 1);

    // An action's success reaches those listening for everything, not only notifications.
    assert(post_action_succeeded() == ESP_OK);
    assert(all.actions == 1 && notifications.actions == 0);
}
