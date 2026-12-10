#include "display_text.hpp"

#include <cstddef>

namespace mosaic::features::notifications {
namespace {
    struct Decoded {
        char32_t character;
        // Bytes taken: the whole character, or as much of a malformed one as fits together.
        size_t length;
        bool valid;
    };

    // One character at `at`, under UTF-8's rules: no overlong forms, surrogates or values
    // past U+10FFFF, and no sequence cut short.
    Decoded decode(std::string_view text, size_t at) {
        const auto byte = [&](size_t i) { return static_cast<unsigned char>(text[i]); };
        const unsigned char lead = byte(at);
        if (lead < 0x80)
            return { lead, 1, true };
        size_t length = 0;
        char32_t value = 0;
        // The range the second byte must be in; later ones are always 0x80 to 0xBF.
        unsigned char low = 0x80;
        unsigned char high = 0xBF;
        if (lead >= 0xC2 && lead <= 0xDF) {
            length = 2;
            value = lead & 0x1F;
        } else if (lead >= 0xE0 && lead <= 0xEF) {
            length = 3;
            value = lead & 0x0F;
            low = lead == 0xE0 ? 0xA0 : 0x80;
            high = lead == 0xED ? 0x9F : 0xBF;
        } else if (lead >= 0xF0 && lead <= 0xF4) {
            length = 4;
            value = lead & 0x07;
            low = lead == 0xF0 ? 0x90 : 0x80;
            high = lead == 0xF4 ? 0x8F : 0xBF;
        } else {
            return { 0, 1, false };
        }
        for (size_t i = 1; i < length; ++i) {
            if (at + i >= text.size() || byte(at + i) < low || byte(at + i) > high)
                return { 0, i, false };
            value = value << 6 | (byte(at + i) & 0x3F);
            low = 0x80;
            high = 0xBF;
        }
        return { value, length, true };
    }

    bool between(char32_t c, char32_t first, char32_t last) {
        return c >= first && c <= last;
    }
    bool regional_indicator(char32_t c) {
        return between(c, 0x1F1E6, 0x1F1FF);
    }
    // Draws nothing by itself, so a font without it loses nothing.
    bool invisible(char32_t c) {
        return between(c, 0x200B, 0x200F) || between(c, 0x202A, 0x202E) || between(c, 0x2060, 0x206F)
            || c == 0xFEFF || between(c, 0xFE00, 0xFE0F) || between(c, 0xE0000, 0xE0FFF);
    }
    // Belongs to the character before it: a combining mark, variation selector, skin tone,
    // tag, or a joiner that pulls in the next character too.
    bool extends(char32_t c) {
        return between(c, 0x0300, 0x036F) || between(c, 0x1AB0, 0x1AFF) || between(c, 0x1DC0, 0x1DFF)
            || between(c, 0x20D0, 0x20FF) || between(c, 0xFE20, 0xFE2F) || between(c, 0x1F3FB, 0x1F3FF)
            || between(c, 0xFE00, 0xFE0F) || between(c, 0xE0000, 0xE0FFF) || c == 0x200D;
    }
    bool control(char32_t c) {
        return c < 0x20 || between(c, 0x7F, 0x9F);
    }
} // namespace

std::string displayable(std::string_view text, Drawable drawable, const void* font) {
    std::string shown;
    shown.reserve(text.size());
    // The last thing shown is a placeholder that what follows can still be part of.
    bool open = false;
    // ...and the next character joins it whatever it is, after a zero-width joiner.
    bool joining = false;
    // ...and it's one regional indicator, so the next one completes its flag.
    bool half_flag = false;
    const auto placeholder = [&](bool can_extend, bool regional) {
        shown += kPlaceholder;
        open = can_extend;
        joining = false;
        half_flag = regional;
    };
    const auto plain = [&](std::string_view bytes) {
        shown += bytes;
        open = false;
    };
    for (size_t at = 0; at < text.size();) {
        const Decoded decoded = decode(text, at);
        const std::string_view bytes = text.substr(at, decoded.length);
        at += decoded.length;
        const char32_t c = decoded.character;
        if (!decoded.valid) {
            placeholder(false, false);
        } else if (c == '\r' || c == '\n') {
            if (c == '\r' && at < text.size() && text[at] == '\n')
                ++at;
            plain("\n");
        } else if (c == '\t') {
            plain(" ");
        } else if (control(c)) {
            placeholder(false, false);
        } else if (open && c >= 0x80 && (joining || extends(c) || (half_flag && regional_indicator(c)))) {
            // Part of the emoji already shown as a placeholder, even if the font has a glyph
            // for this piece of it, such as the joiner.
            joining = c == 0x200D;
            half_flag = false;
        } else if (drawable(font, c)) {
            plain(bytes);
        } else if (invisible(c)) {
            // Nothing to show.
        } else {
            placeholder(true, regional_indicator(c));
        }
    }
    return shown;
}

} // namespace mosaic::features::notifications
