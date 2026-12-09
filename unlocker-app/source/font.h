/*
 * FreeType text rendering (uses system libSceFreeTypeOl, as in OpenOrbis samples/font).
 *
 * Font file is bundled in the pkg at /app0/font.ttf (added by PkgStudio during packaging).
 */
#ifndef FONT_H
#define FONT_H

#include <stdint.h>

#define FONT_MAX_SLOTS 8

int  font_init(const char *path);            /* Initializes FreeType and loads the font; 0 = success */
int  font_size(int px);                      /* Creates a slot at the specified pixel height; returns slot number, <0 = failure */
int  font_line_height(int slot);
int  font_text_width(int slot, const char *utf8);
int  font_fit_chars(int slot, const char *utf8, int max_px);   /* Number of UTF-8 characters that fit within max_px */

void font_draw(int slot, int x, int y_top, const char *utf8, uint32_t color);
/* y_top is the top of the text box; internally aligned by ascent. */

/* Draws with clipping by pixel width: adds character advances until the next character will not fit, then appends "...".
   This replaces "count characters first, then copy bytes": Chinese characters use 3 bytes,
   so the old method truncated names to one-third of their length and could draw past the right edge. */
void font_draw_fit(int slot, int x, int y_top, int max_px, const char *utf8, uint32_t color);

#endif
