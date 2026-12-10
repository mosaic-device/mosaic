#include "../display_text.hpp"
#include "../flow.hpp"
#include "../inbox.hpp"
#include "../store.hpp"

#include <cassert>
#include <cstdio>
#include <string>

using namespace mosaic::features::notifications;

namespace {
Notification make(std::string_view id, std::string_view title = "Build failed on main") {
    Notification n;
    copy_text(n.id, id);
    copy_text(n.source, "GitHub");
    copy_text(n.title, title);
    n.occurred_at = 1'795'000'000;
    return n;
}

void the_field_rules() {
    assert(valid(make("n-0001")));
    // No text is fine.
    assert(make("n-0001").text_view().empty());
    // Empty or unprintable IDs, an empty source or title, and no time are not.
    assert(!valid(make("")));
    assert(!valid(make("tab\tid")));
    assert(!valid(make("caf\xC3\xA9")));
    Notification no_source = make("n-1");
    no_source.source = { };
    assert(!valid(no_source));
    assert(!valid(make("n-1", "")));
    Notification no_time = make("n-1");
    no_time.occurred_at = 0;
    assert(!valid(no_time));
    // A field that doesn't end within its array.
    Notification unterminated = make("n-1");
    unterminated.source.fill('x');
    assert(!valid(unterminated));
    // The longest ID: 63 characters.
    assert(valid(make(std::string(63, 'a'))));
}

void long_text_is_cut_at_a_character() {
    Notification n;
    // "é" is two bytes; a cut through it backs off to before it.
    copy_text(n.source, std::string(30, 'a') + "\xC3\xA9");
    assert(n.source_view() == std::string(30, 'a'));
    copy_text(n.source, std::string(40, 'b'));
    assert(n.source_view() == std::string(31, 'b'));
}

void action_fields_are_checked_before_storage() {
    auto n = make("n-1");
    auto& action = n.actions[0];
    copy_text(action.id, "approve");
    copy_text(action.label, "Approve");
    copy_text(action.running_text, "Approving\xE2\x80\xA6");
    copy_text(action.success_text, "Approved \xE2\x9C\x93");
    action.requires_confirmation = true;
    n.action_count = 1;
    Inbox inbox;
    assert(inbox.accept(n) == Receipt::stored);

    copy_text(n.id, "n-2");
    n.actions[1] = action;
    n.action_count = 2;
    assert(inbox.accept(n) == Receipt::invalid);
    copy_text(n.actions[1].id, "other");
    n.actions[1].running_text = { };
    assert(inbox.accept(n) == Receipt::invalid);
    assert(inbox.waiting() == 1 && inbox.take()->actions[0].success_text == action.success_text);
}

void the_inbox_keeps_new_ones_and_spots_resends() {
    Inbox inbox;
    assert(inbox.waiting() == 0);
    assert(inbox.accept(make("n-1")) == Receipt::stored && inbox.waiting() == 1);
    // A resend after a reconnect changes nothing.
    assert(inbox.accept(make("n-1", "Changed")) == Receipt::duplicate && inbox.waiting() == 1);
    // Invalid ones are never kept.
    assert(inbox.accept(make("")) == Receipt::invalid && inbox.waiting() == 1);
    assert(inbox.accept(make("n-2")) == Receipt::stored && inbox.waiting() == 2);
    assert(inbox.take()->title_view() == "Build failed on main");
    assert(inbox.take()->id_view() == "n-2");
}

void a_full_inbox_forgets_the_oldest() {
    Inbox inbox;
    for (size_t i = 0; i < Inbox::kCapacity; ++i)
        assert(inbox.accept(make("n-" + std::to_string(i))) == Receipt::stored);
    assert(inbox.accept(make("n-0")) == Receipt::duplicate);
    assert(inbox.accept(make("n-new")) == Receipt::stored);
    // n-0 made room, so it counts as new again; the rest are still known.
    assert(inbox.accept(make("n-1")) == Receipt::duplicate);
    assert(inbox.accept(make("n-0")) == Receipt::stored);
}
void new_ones_wait_their_turn_oldest_first() {
    Inbox inbox;
    assert(inbox.waiting() == 0 && !inbox.take());
    inbox.accept(make("n-1"));
    inbox.accept(make("n-2"));
    inbox.accept(make("n-3"));
    // A resend or an invalid one doesn't join the list.
    inbox.accept(make("n-2"));
    inbox.accept(make(""));
    assert(inbox.waiting() == 3);
    assert(inbox.take()->id_view() == "n-1" && inbox.waiting() == 2);
    // One that arrives meanwhile goes to the back.
    inbox.accept(make("n-4"));
    assert(inbox.take()->id_view() == "n-2");
    assert(inbox.take()->id_view() == "n-3");
    assert(inbox.take()->id_view() == "n-4");
    assert(inbox.waiting() == 0 && !inbox.take());
    // Ones already shown are still known.
    assert(inbox.accept(make("n-3")) == Receipt::duplicate && inbox.waiting() == 0);
}

void pending_until_none_shows_or_waits() {
    Inbox inbox;
    assert(!inbox.pending());
    inbox.accept(make("n-1"));
    inbox.accept(make("n-2"));
    assert(inbox.pending());
    inbox.take();
    inbox.take();
    // The last one is still showing.
    assert(inbox.waiting() == 0 && inbox.pending());
    // Taking again finds none: it is done.
    assert(!inbox.take() && !inbox.pending());
    // Cleared ones aren't pending, but one showing still is until it's done.
    inbox.accept(make("n-3"));
    inbox.accept(make("n-4"));
    inbox.take();
    inbox.clear_waiting();
    assert(inbox.pending());
    assert(!inbox.take() && !inbox.pending());
}

void too_many_waiting_drops_the_oldest() {
    Inbox inbox;
    // One already shown makes room before any waiting one.
    inbox.accept(make("shown"));
    inbox.take();
    for (size_t i = 0; i < Inbox::kCapacity - 1; ++i)
        inbox.accept(make("n-" + std::to_string(i)));
    assert(inbox.waiting() == Inbox::kCapacity - 1);
    inbox.accept(make("n-full"));
    assert(inbox.waiting() == Inbox::kCapacity);
    // Now every one is waiting, so the oldest goes and the rest carry on in order.
    assert(inbox.accept(make("n-over")) == Receipt::stored);
    assert(inbox.waiting() == Inbox::kCapacity);
    assert(inbox.take()->id_view() == "n-1" && inbox.waiting() == Inbox::kCapacity - 1);
    for (size_t i = 2; i < Inbox::kCapacity - 1; ++i)
        assert(inbox.take()->id_view() == "n-" + std::to_string(i));
    assert(inbox.take()->id_view() == "n-full");
    assert(inbox.take()->id_view() == "n-over");
    assert(!inbox.take());
}

void unpairing_clears_the_waiting_list() {
    Inbox inbox;
    inbox.accept(make("n-1"));
    inbox.accept(make("n-2"));
    inbox.clear_waiting();
    assert(inbox.waiting() == 0 && !inbox.take());
    assert(inbox.accept(make("n-1")) == Receipt::duplicate);
    assert(inbox.accept(make("n-3")) == Receipt::stored && inbox.take()->id_view() == "n-3");
}

void the_store_shares_the_waiting_list() {
    Notification out;
    // The store is shared with the test before this one.
    store::clear_waiting();
    assert(store::waiting() == 0 && !store::take(out));
    bool first = false;
    store::accept(make("w-1"), first);
    store::accept(make("w-2"), first);
    assert(store::waiting() == 2 && store::take(out) && out.id_view() == "w-1");
    assert(store::waiting() == 1 && store::pending());
    store::clear_waiting();
    assert(store::waiting() == 0 && store::pending());
    assert(!store::take(out) && !store::pending());
}

void only_the_first_of_a_run_is_first() {
    Notification out;
    bool first = false;
    // Nothing showing or waiting: it starts a run.
    assert(store::accept(make("r-1"), first) == Receipt::stored && first);
    // Others join it while it waits, and while it shows.
    assert(store::accept(make("r-2"), first) == Receipt::stored && !first);
    store::take(out);
    store::take(out);
    assert(store::accept(make("r-3"), first) == Receipt::stored && !first);
    // A resend or an invalid one is never first.
    store::take(out);
    store::take(out);
    assert(!store::pending());
    assert(store::accept(make("r-3"), first) == Receipt::duplicate && !first);
    assert(store::accept(make(""), first) == Receipt::invalid && !first);
    // Once every one is done, the next starts a new run.
    assert(store::accept(make("r-4"), first) == Receipt::stored && first);
}

void incoming_then_detail_or_dismissed() {
    using View = Flow::View;
    Flow flow;
    assert(!flow.start(0, false) && flow.view() == View::none && !flow.open_detail());
    assert(flow.start(1'000, true) && flow.view() == View::incoming);
    // View opens the detail, which stays however long it's open.
    assert(flow.open_detail() && flow.view() == View::detail);
    assert(!flow.open_detail());
    assert(!flow.timed_out(1'000 + 10 * Flow::kIncomingMs));
    // Back from the detail, with nothing else waiting.
    assert(!flow.finish(2'000, false) && flow.view() == View::none);
    // Not now.
    assert(flow.start(3'000, true));
    assert(!flow.finish(4'000, false) && flow.view() == View::none && !flow.timed_out(1'000'000));
    // Nothing to finish.
    assert(!flow.finish(5'000, true) && flow.view() == View::none);
}

void an_untouched_notification_times_out() {
    Flow flow;
    flow.start(5'000, true);
    assert(!flow.timed_out(5'000 + Flow::kIncomingMs - 1));
    assert(flow.timed_out(5'000 + Flow::kIncomingMs));
    assert(!flow.finish(5'000 + Flow::kIncomingMs, false) && !flow.timed_out(5'000 + Flow::kIncomingMs + 1));
    // Across the clock wrapping around.
    flow.start(0xFFFF'F000, true);
    assert(!flow.timed_out(0x0000'0100));
    assert(flow.timed_out(0xFFFF'F000 + Flow::kIncomingMs));
}

void new_ones_wait_until_the_open_one_is_done() {
    using View = Flow::View;
    Flow flow;
    flow.start(0, true);
    flow.open_detail();
    // More arrive while reading: the detail stays.
    assert(!flow.start(10'000, true) && flow.view() == View::detail);
    // Back opens the next on the incoming view, with its own full time.
    assert(flow.finish(20'000, true) && flow.view() == View::incoming);
    assert(!flow.timed_out(20'000 + Flow::kIncomingMs - 1));
    // Timing out finishes it and opens the next.
    assert(flow.timed_out(20'000 + Flow::kIncomingMs));
    assert(flow.finish(20'000 + Flow::kIncomingMs, true) && flow.view() == View::incoming);
    assert(!flow.timed_out(20'000 + Flow::kIncomingMs + 1));
    assert(flow.finish(60'000, true));
    // The last one closes the screen.
    assert(!flow.finish(70'000, false) && flow.view() == View::none);
}

// The fonts' glyphs: Latin-1 and Latin Extended-A, some punctuation, and the euro sign.
bool latin(const void*, char32_t c) {
    return (c >= 0x20 && c <= 0x7E) || (c >= 0xA0 && c <= 0x17F) || c == 0x2014 || c == 0x2026 || c == 0x20AC;
}
std::string shown(std::string_view text) {
    return displayable(text, latin, nullptr);
}
const std::string P(kPlaceholder);

void what_the_fonts_have_shows_as_is() {
    assert(shown("Build failed on main") == "Build failed on main");
    // "Cafe" with an acute e, an em dash, a euro sign and an ellipsis.
    const std::string latin_text = "Caf\xC3\xA9 \xE2\x80\x94 5 \xE2\x82\xAC\xE2\x80\xA6";
    assert(shown(latin_text) == latin_text);
    assert(shown("").empty());
}

void each_missing_character_is_one_placeholder() {
    // Cyrillic and Chinese: one per character, spaces and punctuation kept.
    assert(shown("\xD0\x9F\xD1\x80\xD0\xB8 \xE4\xB8\x96\xE7\x95\x8C!") == P + P + P + " " + P + P + "!");
    // An emoji, and two in a row.
    assert(shown("Ship it \xF0\x9F\x9A\x80") == "Ship it " + P);
    assert(shown("\xF0\x9F\x8E\x89\xF0\x9F\x8E\x89 done") == P + P + " done");
    // A combining accent the fonts lack, after a letter they have.
    assert(shown("e\xCC\x81") == "e" + P);
    // The placeholder itself, sent as text, looks the same.
    assert(shown(P) == P);
}

void a_whole_emoji_is_one_placeholder() {
    // Thumbs up with a skin tone; a heart with its emoji variation selector.
    assert(shown("\xF0\x9F\x91\x8D\xF0\x9F\x8F\xBD ok") == P + " ok");
    assert(shown("\xE2\x9D\xA4\xEF\xB8\x8F") == P);
    // A family: three people joined by zero-width joiners.
    assert(shown("\xF0\x9F\x91\xA8\xE2\x80\x8D\xF0\x9F\x91\xA9\xE2\x80\x8D\xF0\x9F\x91\xA7") == P);
    // Two flags, each a pair of regional indicators.
    assert(shown("\xF0\x9F\x87\xBA\xF0\x9F\x87\xB8\xF0\x9F\x87\xAB\xF0\x9F\x87\xB7") == P + P);
    // England's flag: a black flag and tag characters.
    assert(shown("\xF0\x9F\x8F\xB4\xF3\xA0\x81\xA7\xF3\xA0\x81\xA2\xF3\xA0\x81\xA5\xF3\xA0\x81\xAE\xF3\xA0\x81\xA7"
                 "\xF3\xA0\x81\xBF")
        == P);
    // Text right after a joiner isn't swallowed.
    assert(shown("\xF0\x9F\x91\xA8\xE2\x80\x8D"
                 "a")
        == P + "a");
}

void invisible_and_control_characters() {
    // A variation selector after a letter the fonts have draws nothing; so do a zero-width
    // space and a byte order mark.
    assert(shown("\xC2\xA9\xEF\xB8\x8F") == "\xC2\xA9");
    assert(shown("a\xE2\x80\x8B"
                 "b\xEF\xBB\xBF")
        == "ab");
    // Tabs, CR and CR LF; other controls are visible.
    assert(shown("a\tb\r\nc\rd\ne") == "a b\nc\nd\ne");
    assert(shown("a\x01"
                 "b\x7F"
                 "c\xC2\x85")
        == "a" + P + "b" + P + "c" + P);
}

void malformed_utf8_never_cuts_the_text() {
    // A stray byte, a lone continuation byte, and a sequence cut short: one placeholder each.
    assert(shown("a\xFF"
                 "b")
        == "a" + P + "b");
    assert(shown("a\x80"
                 "b")
        == "a" + P + "b");
    assert(shown("a\xE2\x82"
                 "b")
        == "a" + P + "b");
    assert(shown("end\xF0\x9F\x9A") == "end" + P);
    // Overlong forms, surrogates and values past U+10FFFF aren't characters.
    assert(shown("\xC0\xAF"
                 "x")
        == P + P + "x");
    assert(shown("\xED\xA0\x80"
                 "x")
        == P + P + P + "x");
    assert(shown("\xF4\x90\x80\x80"
                 "x")
        == P + P + P + P + "x");
    // A malformed byte after an emoji isn't taken as part of it.
    assert(shown("\xF0\x9F\x9A\x80\xCC") == P + P);
}

// True if `text` is well-formed UTF-8 and `ok` accepts every character in it.
bool each_character(std::string_view text, bool (*ok)(char32_t)) {
    for (size_t at = 0; at < text.size();) {
        const auto lead = static_cast<unsigned char>(text[at]);
        const size_t length = lead < 0x80 ? 1 : lead < 0xE0 ? 2 : lead < 0xF0 ? 3 : 4;
        if (at + length > text.size())
            return false;
        char32_t c = length == 1 ? lead : lead & (0x7F >> length);
        for (size_t i = 1; i < length; ++i) {
            const auto next = static_cast<unsigned char>(text[at + i]);
            if ((next & 0xC0) != 0x80)
                return false;
            c = c << 6 | (next & 0x3F);
        }
        if (!ok(c))
            return false;
        at += length;
    }
    return true;
}

void any_bytes_become_drawable_text() {
    // Random bytes, weighted toward UTF-8 lead and continuation bytes, always come out as
    // text the font can draw.
    uint32_t seed = 196;
    const auto next = [&] { return seed = seed * 1'103'515'245u + 12'345u; };
    for (int round = 0; round < 2'000; ++round) {
        std::string bytes(next() % 48, '\0');
        for (char& b : bytes) {
            const uint32_t r = next() >> 16;
            b = static_cast<char>(r % 3 == 0 ? 0x80 + r % 0x40 : r % 3 == 1 ? 0xC0 + r % 0x40 : r % 0x80);
        }
        assert(each_character(shown(bytes), [](char32_t c) { return c == '\n' || c == 0xFFFD || latin(nullptr, c); }));
    }
}
} // namespace

int main() {
    the_field_rules();
    long_text_is_cut_at_a_character();
    action_fields_are_checked_before_storage();
    the_inbox_keeps_new_ones_and_spots_resends();
    a_full_inbox_forgets_the_oldest();
    new_ones_wait_their_turn_oldest_first();
    pending_until_none_shows_or_waits();
    too_many_waiting_drops_the_oldest();
    unpairing_clears_the_waiting_list();
    the_store_shares_the_waiting_list();
    only_the_first_of_a_run_is_first();
    incoming_then_detail_or_dismissed();
    an_untouched_notification_times_out();
    new_ones_wait_until_the_open_one_is_done();
    what_the_fonts_have_shows_as_is();
    each_missing_character_is_one_placeholder();
    a_whole_emoji_is_one_placeholder();
    invisible_and_control_characters();
    malformed_utf8_never_cuts_the_text();
    any_bytes_become_drawable_text();
    std::puts("Notification tests passed");
}
