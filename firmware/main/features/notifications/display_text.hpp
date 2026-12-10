#pragma once

#include <string>
#include <string_view>

namespace mosaic::features::notifications {

// What stands in for a character the fonts can't draw: U+FFFD, which they don't have
// either, so the display draws its missing-glyph box for it, the same one every time.
inline constexpr std::string_view kPlaceholder = "\xEF\xBF\xBD";

// Whether the font a piece of text will be drawn in has a glyph for `character`.
using Drawable = bool (*)(const void* font, char32_t character);

// `text` as it can be shown in `font`. Each character the font can't draw becomes one
// placeholder, and so does a whole emoji, with its skin tone, variation selector or
// joined parts, and each malformed UTF-8 sequence; the text after it carries on.
// Invisible format characters go, tabs become spaces, and CR and CR LF become LF.
std::string displayable(std::string_view text, Drawable drawable, const void* font);

} // namespace mosaic::features::notifications
