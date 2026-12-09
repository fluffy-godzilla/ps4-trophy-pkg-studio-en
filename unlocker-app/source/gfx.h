/*
 * Minimal framebuffer drawing (sceVideoOut + direct memory).
 *
 * 1920x1080 / 32-bit, double-buffered. Pixel format matches OpenOrbis samples/_common/graphics.cpp:
 *   0x80000000 | (r << 16) | (g << 8) | b
 */
#ifndef GFX_H_INCLUDED
#define GFX_H_INCLUDED

#include <stdint.h>

#define GFX_WIDTH  1920
#define GFX_HEIGHT 1080

#define GFX_RGB(r, g, b) \
    (0x80000000u | ((uint32_t)(r) << 16) | ((uint32_t)(g) << 8) | (uint32_t)(b))

int  gfx_init(void);
int  gfx_ready(void);

void gfx_clear(uint32_t color);
void gfx_fill(int x, int y, int w, int h, uint32_t color);
void gfx_frame_rect(int x, int y, int w, int h, int t, uint32_t color);

/* 8-bit grayscale bitmap with alpha blending (used by font.c). */
void gfx_blit_alpha(int x, int y, const uint8_t *src, int w, int h, int pitch, uint32_t color);

/* Call after drawing: submit and wait until the frame is displayed (double buffering requires this,
   or the next frame may write to the buffer currently being displayed). */
void gfx_present(void);

/* Must be called before exiting: delete the flip event queue, close video out, and release direct memory.
   Returning without cleanup causes a kernel error while reclaiming the process (CE-34878-0). */
void gfx_shutdown(void);

#endif
