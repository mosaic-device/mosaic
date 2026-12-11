#include "../actions.hpp"

#include <cassert>
#include <cstdio>
#include <string>

using namespace mosaic::features::notifications;
using Phase = Actions::Phase;

namespace {
Action make_action(std::string_view id, std::string_view label, bool confirm) {
    Action action;
    copy_text(action.id, id);
    copy_text(action.label, label);
    copy_text(action.running_text, std::string(label) + "ing");
    copy_text(action.success_text, std::string(label) + "d");
    action.requires_confirmation = confirm;
    return action;
}

// A review request offering Approve, which needs confirming, and a second action that doesn't.
Notification review(std::string_view id = "n-1") {
    Notification n;
    copy_text(n.id, id);
    copy_text(n.source, "GitHub");
    copy_text(n.title, "Review requested");
    n.occurred_at = 1'795'000'000;
    n.actions[0] = make_action("approve", "Approve", true);
    n.actions[1] = make_action("rerun", "Rerun", false);
    n.action_count = 2;
    return n;
}

RequestId id(uint8_t seed) {
    std::array<uint8_t, 16> random { };
    random.fill(seed);
    return make_request_id(random);
}

ActionResult answer(const ActionRequest& request, Outcome outcome, std::string_view reason = "") {
    ActionResult result;
    result.notification_id = request.notification_id;
    result.action_id = request.action_id;
    result.request_id = request.request_id;
    result.outcome = outcome;
    copy_text(result.reason, reason);
    return result;
}

Actions online(const Notification& n = review()) {
    Actions actions;
    actions.show(n);
    actions.set_online(true);
    return actions;
}

// Presses Approve twice and returns what it sent.
ActionRequest approve(Actions& actions, uint32_t now, uint8_t seed) {
    assert(!actions.press(0, now, id(seed)));
    const auto request = actions.press(0, now + 1, id(seed));
    assert(request);
    return *request;
}

void request_ids_are_lowercase_hex() {
    std::array<uint8_t, 16> random { };
    for (size_t i = 0; i < random.size(); ++i)
        random[i] = static_cast<uint8_t>(i * 17);
    const RequestId made = make_request_id(random);
    assert(std::string(made.data()) == "00112233445566778899aabbccddeeff");
    assert(made[32] == '\0');
}

void ready_actions_show_their_labels_and_take_focus() {
    Actions actions = online();
    assert(actions.count() == 2);
    const auto approve = actions.view(0);
    assert(approve.text == "Approve" && approve.available && approve.reason.empty() && !approve.busy);
    assert(actions.first_available() == 0);
    // No actions: nothing to focus.
    Notification plain = review();
    plain.action_count = 0;
    Actions none = online(plain);
    assert(none.count() == 0 && !none.first_available());
}

void confirmation_takes_two_presses_within_ten_seconds() {
    Actions actions = online();
    assert(!actions.press(0, 1'000, id(1)));
    assert(actions.phase(0) == Phase::confirming);
    assert(actions.view(0).text == Actions::kConfirm && actions.view(0).available);
    // It reverts if the second press doesn't come in time.
    assert(!actions.tick(1'000 + Actions::kConfirmMs - 1));
    assert(actions.tick(1'000 + Actions::kConfirmMs));
    assert(actions.phase(0) == Phase::ready && actions.view(0).text == "Approve");
    // In time, it runs.
    assert(!actions.press(0, 20'000, id(2)));
    const auto request = actions.press(0, 29'999, id(2));
    assert(request && actions.phase(0) == Phase::running);
    assert(std::string(request->notification_id.data()) == "n-1");
    assert(std::string(request->action_id.data()) == "approve");
    assert(request->request_id == id(2));
}

void an_action_without_confirmation_runs_at_once() {
    Actions actions = online();
    const auto request = actions.press(1, 0, id(3));
    assert(request && actions.phase(1) == Phase::running);
}

void running_shows_busy_and_blocks_every_action() {
    Actions actions = online();
    approve(actions, 0, 1);
    const auto running = actions.view(0);
    assert(running.text == "Approveing" && running.busy && !running.available);
    // Neither can be pressed again while it runs.
    assert(!actions.press(0, 10, id(9)) && !actions.press(1, 10, id(9)));
    assert(!actions.view(1).available && !actions.first_available());
}

void a_first_press_lapses_when_another_runs() {
    Actions actions = online();
    assert(!actions.press(0, 0, id(1)));
    assert(actions.press(1, 5, id(2)));
    assert(actions.phase(0) == Phase::ready);
}

void success_shows_its_text_and_stays_disabled() {
    Actions actions = online();
    const auto request = approve(actions, 0, 1);
    assert(actions.receive(answer(request, Outcome::succeeded)) == Phase::succeeded);
    const auto done = actions.view(0);
    assert(actions.phase(0) == Phase::succeeded && done.text == "Approved" && !done.available && done.reason.empty());
    // The other action is free again.
    assert(actions.first_available() == 1);
    // Going offline doesn't change it.
    actions.set_online(false);
    assert(actions.view(0).text == "Approved" && actions.view(0).reason.empty());
}

void a_final_failure_shows_the_reason_and_stays_disabled() {
    Actions actions = online();
    const auto request = approve(actions, 0, 1);
    assert(actions.receive(answer(request, Outcome::failed_final, "PR already merged")));
    const auto failed = actions.view(0);
    assert(failed.text == "Approve" && failed.reason == "PR already merged" && !failed.available);
    assert(!actions.press(0, 100, id(2)));
}

void a_retryable_failure_can_try_again_as_a_new_attempt() {
    Actions actions = online();
    const auto first = approve(actions, 0, 1);
    assert(actions.receive(answer(first, Outcome::failed_retryable, "Couldn't reach GitHub")));
    const auto failed = actions.view(0);
    assert(failed.text == "Approve" && failed.reason == "Couldn't reach GitHub" && failed.available);
    // A new attempt needs confirming again and has a new ID.
    assert(!actions.press(0, 100, id(2)));
    assert(actions.view(0).text == Actions::kConfirm);
    // An expired confirmation goes back to the failure.
    assert(actions.tick(100 + Actions::kConfirmMs));
    assert(actions.view(0).reason == "Couldn't reach GitHub");
    const auto second = approve(actions, 20'000, 2);
    assert(second.request_id == id(2) && second.request_id != first.request_id);
}

void no_result_in_time_is_unconfirmed_and_replays_the_same_attempt() {
    Actions actions = online();
    const auto first = approve(actions, 0, 1);
    assert(!actions.tick(1 + Actions::kResultMs - 1));
    assert(actions.tick(1 + Actions::kResultMs));
    assert(actions.phase(0) == Phase::unconfirmed);
    const auto lost = actions.view(0);
    assert(lost.text == "Approve" && lost.reason == Actions::kUnconfirmed && lost.available);
    // A late result for it is ignored: it's no longer running.
    assert(!actions.receive(answer(first, Outcome::succeeded)));
    // Pressing again, confirmed, asks about the same attempt.
    const auto again = approve(actions, 20'000, 7);
    assert(again.request_id == first.request_id);
    assert(actions.receive(answer(again, Outcome::succeeded)));
    assert(actions.phase(0) == Phase::succeeded);
}

void unknown_or_malformed_results_are_unconfirmed() {
    for (const auto& [outcome, reason] : { std::pair { Outcome::unknown, "" }, std::pair { Outcome::failed_final, "" },
             std::pair { Outcome::failed_retryable, "tab\there" } }) {
        Actions actions = online();
        const auto request = approve(actions, 0, 1);
        assert(actions.receive(answer(request, outcome, reason)) == Phase::unconfirmed);
        assert(actions.phase(0) == Phase::unconfirmed);
        // Not leave for a new attempt: the next one replays.
        assert(approve(actions, 100, 2).request_id == request.request_id);
    }
}

void results_for_other_attempts_are_ignored() {
    Actions actions = online();
    const auto request = approve(actions, 0, 1);
    auto other = answer(request, Outcome::succeeded);
    other.request_id = id(2);
    assert(!actions.receive(other));
    other = answer(request, Outcome::succeeded);
    copy_text(other.notification_id, "n-2");
    assert(!actions.receive(other));
    other = answer(request, Outcome::succeeded);
    copy_text(other.action_id, "rerun");
    assert(!actions.receive(other));
    assert(actions.phase(0) == Phase::running);
}

void offline_dims_actions_and_unconfirms_a_running_one() {
    Actions actions;
    actions.show(review());
    // Starts offline until told otherwise.
    assert(actions.view(0).reason == Actions::kOffline && !actions.view(0).available);
    assert(!actions.press(0, 0, id(1)) && actions.phase(0) == Phase::ready);
    assert(actions.set_online(true) && !actions.set_online(true));
    // A first press is dropped by going offline.
    assert(!actions.press(0, 0, id(1)));
    actions.set_online(false);
    assert(actions.phase(0) == Phase::ready && actions.view(0).reason == Actions::kOffline);
    actions.set_online(true);
    // A running one can't be confirmed once the connection drops.
    const auto request = approve(actions, 0, 1);
    actions.set_online(false);
    assert(actions.phase(0) == Phase::unconfirmed && actions.view(0).reason == Actions::kOffline);
    actions.set_online(true);
    assert(actions.view(0).reason == Actions::kUnconfirmed);
    assert(approve(actions, 100, 2).request_id == request.request_id);
}

void a_failed_send_is_unconfirmed() {
    Actions actions = online();
    const auto request = approve(actions, 0, 1);
    actions.send_failed();
    assert(actions.phase(0) == Phase::unconfirmed);
    assert(approve(actions, 10, 2).request_id == request.request_id);
}

void another_notification_starts_over() {
    Actions actions = online();
    const auto request = approve(actions, 0, 1);
    actions.show(review("n-2"));
    assert(actions.phase(0) == Phase::ready);
    // The old one's result no longer matters.
    assert(!actions.receive(answer(request, Outcome::succeeded)));
    // Still online.
    assert(actions.view(0).available);
}
} // namespace

int main() {
    request_ids_are_lowercase_hex();
    ready_actions_show_their_labels_and_take_focus();
    confirmation_takes_two_presses_within_ten_seconds();
    an_action_without_confirmation_runs_at_once();
    running_shows_busy_and_blocks_every_action();
    a_first_press_lapses_when_another_runs();
    success_shows_its_text_and_stays_disabled();
    a_final_failure_shows_the_reason_and_stays_disabled();
    a_retryable_failure_can_try_again_as_a_new_attempt();
    no_result_in_time_is_unconfirmed_and_replays_the_same_attempt();
    unknown_or_malformed_results_are_unconfirmed();
    results_for_other_attempts_are_ignored();
    offline_dims_actions_and_unconfirms_a_running_one();
    a_failed_send_is_unconfirmed();
    another_notification_starts_over();
    std::puts("Action tests passed");
}
