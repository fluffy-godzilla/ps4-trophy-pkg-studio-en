/*
 * UI: trophy list + manual unlock + unlock all (with progress/countdown)
 *
 * Controls:
 *   ↑/↓        Move cursor (L2/R2 to change pages)
 *   X          Unlock selected trophy
 *   L1 + ○     Unlock all (follows order file; press again while running to stop)
 *   △          Refresh unlock status
 *   □          Switch trophy set (collection games with multiple NPCOMMIDs in npbind only)
 *   ○          No longer exits the program (on the completion screen, ○ returns to the list)
 *
 * Close the app using PS button → "Close Application": exiting a PS4 big app by itself triggers
 * a crash report, so this UI remains resident and pressing ○ no longer ends the process.
 *
 * All timing uses sceKernelGetProcessTime() (monotonic microseconds), not frame counts:
 * each frame takes over 60ms (rendering 1920x1080, drawing each character, and waiting for flip);
 * treating 50 frames as 1 second would make a 1-second delay in the order file take over 3 seconds.
 */
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

#include <orbis/libkernel.h>
#include <orbis/Pad.h>

#include "gfx.h"
#include "font.h"
#include "ui.h"
#include "log.h"

#define BG          GFX_RGB(16, 18, 24)
#define PANEL       GFX_RGB(28, 32, 42)
#define PANEL2      GFX_RGB(44, 52, 68)
#define TEXT        GFX_RGB(232, 236, 244)
#define TEXT_DIM    GFX_RGB(140, 150, 168)
#define TEXT_LOCKED GFX_RGB(104, 112, 128)  /* Locked: dim text */
#define ACCENT      GFX_RGB(64, 156, 255)
#define GREEN       GFX_RGB(78, 201, 126)
#define YELLOW      GFX_RGB(240, 196, 92)

#define US_PER_SEC  1000000ULL
#define ROW_H       68      /* Two lines: name + description */
#define LIST_TOP    176
#define LIST_ROWS   11      /* 11*68=748, leaving room for the status bar */
#define LIST_X      96
#define LIST_W      (GFX_WIDTH - 96 * 2)

/* Keep important text on the left half: some TVs/screenshots crop the right side, hiding right-aligned text. */
#define SAFE_TEXT_W 1200
#define STATUS_X    (LIST_X + 1320)
#define BAR_W       1480

static int s_font_title = -1;
static int s_font_row = -1;
static int s_font_small = -1;

static int s_cur;
static int s_top;
static int s_mode;                /* 0 = list, 1 = unlock-all in progress, 2 = complete, 3 = select trophy set */
static int s_game_sel;            /* Cursor in the selection panel */
static int s_plan_id[512];
static int s_plan_delay[512];
static int s_plan_len;
static int s_plan_pos;
static uint64_t s_wait_until;     /* Absolute time; 0 = no wait */
static int s_ok, s_skip, s_fail;
static uint64_t s_toast_until;
static uint64_t s_l1_until;       /* Combo-key grace period after L1 is released */
static char s_toast[192];

/* ---------------- Helpers ---------------- */

static uint64_t now_us(void)
{
    return sceKernelGetProcessTime();
}

static void toast(const char *fmt, ...)
{
    va_list ap;

    va_start(ap, fmt);
    vsnprintf(s_toast, sizeof(s_toast), fmt, ap);
    va_end(ap);

    s_toast_until = now_us() + 3ULL * US_PER_SEC;
}

static int clamp(int v, int lo, int hi)
{
    if (v < lo) return lo;
    if (v > hi) return hi;
    return v;
}

/* All text goes through here: constrain width, append ellipsis if truncated, never draw off-screen. */
static void text(int slot, int x, int y, int max_w, const char *s, uint32_t color)
{
    font_draw_fit(slot, x, y, max_w, s, color);
}

/* ---------------- Drawing ---------------- */

static void draw_header(int total, int unlocked)
{
    char buf[128];

    gfx_fill(0, 0, GFX_WIDTH, 120, PANEL);
    gfx_fill(0, 118, GFX_WIDTH, 2, ACCENT);

    text(s_font_title, LIST_X, 26, 420, "Trophy Unlocker", TEXT);

    snprintf(buf, sizeof(buf), "User %d", api_user_id());
    text(s_font_small, LIST_X + 320, 42, 300, buf, TEXT_DIM);

    /* Previously drawn at the far right; when the right side was cropped, only "Unlocked" remained. */
    snprintf(buf, sizeof(buf), "Unlocked %d / %d", unlocked, total);
    text(s_font_small, LIST_X + 660, 42, 420, buf, GREEN);

    /* Collection games: clearly show which title is currently registered; updates when switched. */
    if (api_game_count() > 1) {
        char cm[32];
        char gbuf[192];
        uint32_t lab = 0;

        if (api_game_info(api_game_cur(), cm, sizeof(cm), &lab) == 0) {
            snprintf(gbuf, sizeof(gbuf),
                     "%d trophy sets in package   Current %d/%d: %s   Service Label %u",
                     api_game_count(), api_game_cur() + 1, api_game_count(),
                     cm, (unsigned)lab);
            text(s_font_small, LIST_X, 76, SAFE_TEXT_W, gbuf, ACCENT);
        }
    }
}

static const char *grade_text(int g)
{
    switch (g) {
        case 1: return "Platinum";
        case 2: return "Gold";
        case 3: return "Silver";
        case 4: return "Bronze";
        default: return "";
    }
}

static uint32_t grade_color(int g)
{
    switch (g) {
        case 1: return GFX_RGB(255, 240, 160);   /* Platinum: brightest */
        case 2: return GFX_RGB(255, 205, 90);    /* Gold */
        case 3: return GFX_RGB(205, 218, 235);   /* Silver */
        case 4: return GFX_RGB(205, 145, 105);   /* Bronze */
        default: return TEXT_DIM;
    }
}

static void draw_row(int y, int id, const char *name, const char *desc,
                     int is_unlocked, int grade, int selected)
{
    char buf[32];

    gfx_fill(LIST_X, y, LIST_W, ROW_H - 6, selected ? PANEL2 : PANEL);
    if (selected)
        gfx_fill(LIST_X, y, 6, ROW_H - 6, ACCENT);

    snprintf(buf, sizeof(buf), "%03d", id);
    text(s_font_small, LIST_X + 26, y + 20, 90, buf, selected ? ACCENT : TEXT_DIM);

    /* Unlocked = bright (white / green); locked = dim. */
    text(s_font_row, LIST_X + 116, y + 4,
         STATUS_X - (LIST_X + 116) - 32, name,
         is_unlocked ? TEXT : TEXT_LOCKED);
    text(s_font_small, LIST_X + 116, y + 36,
         STATUS_X - (LIST_X + 116) - 140, desc,
         is_unlocked ? GREEN : TEXT_LOCKED);

    /* Trophy grade: Platinum / Gold / Silver / Bronze, placed left of the status column. */
    if (grade > 0 && grade < 5)
        text(s_font_small, STATUS_X - 120, y + 20, 110,
             grade_text(grade), grade_color(grade));

    if (is_unlocked)
        text(s_font_small, STATUS_X, y + 22, 180, "Unlocked", GREEN);
}

static void draw_footer(void)
{
    gfx_fill(0, GFX_HEIGHT - 96, GFX_WIDTH, 96, PANEL);
    if (api_game_count() > 1)
        text(s_font_small, LIST_X, GFX_HEIGHT - 74, SAFE_TEXT_W + 400,
             "↑↓ Select   L2/R2 Page   X Unlock   L1+○ Unlock All   △ Refresh   □ Switch Set", TEXT_DIM);
    else
        text(s_font_small, LIST_X, GFX_HEIGHT - 74, SAFE_TEXT_W + 400,
             "↑↓ Select   L2/R2 Page   X Unlock   L1+○ Unlock All   △ Refresh", TEXT_DIM);
    text(s_font_small, LIST_X, GFX_HEIGHT - 38, SAFE_TEXT_W + 400,
         "Close app: press PS button → Close Application (○ no longer exits)", TEXT_DIM);
}

/* Gets the name at a given position in the plan; returns a placeholder if unavailable. */
static void plan_name(int id, char *out, int cap, int *unlocked)
{
    if (id < 0 || api_get(id, out, cap, unlocked) != 0 || !out[0])
        snprintf(out, (size_t)cap, "(No Name)");
}

static void draw_auto_panel(void)
{
    int y = GFX_HEIGHT - 300;
    int bar_y = y + 166;
    int done = s_plan_pos > s_plan_len ? s_plan_len : s_plan_pos;
    uint64_t t = now_us();
    int cur_id = (s_plan_pos < s_plan_len) ? s_plan_id[s_plan_pos] : -1;
    char buf[320];
    char name[128];
    int u = 0;
    int pct = s_plan_len > 0 ? done * 100 / s_plan_len : 0;

    gfx_fill(0, y, GFX_WIDTH, 300, PANEL);
    gfx_fill(0, y, GFX_WIDTH, 2, ACCENT);

    /* First line: progress + ID (the user requested that the trophy ID also be shown during unlock-all). */
    if (cur_id >= 0)
        snprintf(buf, sizeof(buf), "Unlock All   %d / %d    ID %03d",
                 s_plan_pos + 1, s_plan_len, cur_id);
    else
        snprintf(buf, sizeof(buf), "Unlock All   %d / %d", s_plan_pos + 1, s_plan_len);
    text(s_font_row, LIST_X, y + 20, SAFE_TEXT_W, buf, TEXT);

    /* Second line: name of this ID. */
    if (cur_id >= 0) {
        plan_name(cur_id, name, sizeof(name), &u);
        snprintf(buf, sizeof(buf), "Name: %s%s", name, u ? "   (already unlocked; will be skipped)" : "");
    } else {
        snprintf(buf, sizeof(buf), "Name: —");
    }
    text(s_font_small, LIST_X, y + 70, SAFE_TEXT_W, buf, TEXT_DIM);

    /* Third line: real-time countdown in seconds + next ID. */
    if (s_wait_until > t) {
        uint64_t rem = s_wait_until - t;
        int sec = (int)((rem + US_PER_SEC - 1) / US_PER_SEC);
        snprintf(buf, sizeof(buf), "Waiting %d sec    Next ID %03d", sec,
                 cur_id >= 0 ? cur_id : 0);
        text(s_font_small, LIST_X, y + 112, SAFE_TEXT_W, buf, YELLOW);
    } else {
        text(s_font_small, LIST_X, y + 112, SAFE_TEXT_W, "Unlocking...", YELLOW);
    }

    gfx_fill(LIST_X, bar_y, BAR_W, 18, PANEL2);
    if (s_plan_len > 0)
        gfx_fill(LIST_X, bar_y, BAR_W * done / s_plan_len, 18, ACCENT);

    snprintf(buf, sizeof(buf), "%d%%", pct);
    text(s_font_small, LIST_X + BAR_W + 24, bar_y - 6, 140, buf, TEXT_DIM);

    snprintf(buf, sizeof(buf), "Success %d   Skipped %d   Failed %d      (L1+○ Stop)",
             s_ok, s_skip, s_fail);
    text(s_font_small, LIST_X, y + 226, SAFE_TEXT_W, buf, TEXT_DIM);
}

static void draw_done_panel(void)
{
    int y = GFX_HEIGHT - 300;
    char buf[256];

    gfx_fill(0, y, GFX_WIDTH, 300, PANEL);
    gfx_fill(0, y, GFX_WIDTH, 2, GREEN);

    text(s_font_row, LIST_X, y + 40, SAFE_TEXT_W, "Complete", GREEN);

    snprintf(buf, sizeof(buf), "Unlocked %d, skipped already-unlocked %d, failed %d",
             s_ok, s_skip, s_fail);
    text(s_font_small, LIST_X, y + 110, SAFE_TEXT_W, buf, TEXT);

    text(s_font_small, LIST_X, y + 180, SAFE_TEXT_W, "X Return to List    Press PS button to close app", TEXT_DIM);
}

static void draw_toast(void)
{
    int w;
    uint64_t t = now_us();

    if (t >= s_toast_until || !s_toast[0])
        return;

    /* Left-aligned at a fixed position: a centered box would disappear if cropped on the right. */
    w = font_text_width(s_font_small, s_toast) + 64;
    if (w > SAFE_TEXT_W)
        w = SAFE_TEXT_W;

    gfx_fill(LIST_X, 132, w, 56, PANEL2);
    gfx_frame_rect(LIST_X, 132, w, 56, 2, ACCENT);
    text(s_font_small, LIST_X + 32, 146, w - 48, s_toast, TEXT);
}

/* Collection games: a package contains multiple NPCOMMIDs; select the specific title after launch. */
static void draw_game_panel(void)
{
    int n = api_game_count();
    int top = 180;
    int rows_y = top + 96;
    int bottom = rows_y + n * 64 + 72;
    char buf[256];

    gfx_fill(0, top - 40, GFX_WIDTH, bottom - (top - 40), PANEL);
    gfx_fill(0, top - 40, GFX_WIDTH, 2, ACCENT);

    text(s_font_title, LIST_X, top - 24, SAFE_TEXT_W, "Select Trophy Set", TEXT);
    snprintf(buf, sizeof(buf), "%d separate trophy sets in this package; selecting one registers it and refreshes the trophy list", n);
    text(s_font_small, LIST_X, top + 36, SAFE_TEXT_W, buf, TEXT_DIM);

    for (int i = 0; i < n; i++) {
        char cm[32];
        uint32_t lab = 0;
        int y = rows_y + i * 64;

        if (api_game_info(i, cm, sizeof(cm), &lab) != 0)
            continue;

        gfx_fill(LIST_X, y, LIST_W, 56, i == s_game_sel ? PANEL2 : PANEL);
        if (i == s_game_sel)
            gfx_fill(LIST_X, y, 6, 56, ACCENT);

        snprintf(buf, sizeof(buf), "%d / %d    %s    Service Label %u%s",
                 i + 1, n, cm, (unsigned)lab,
                 i == api_game_cur() ? "   (Current)" : "");
        text(s_font_row, LIST_X + 26, y + 14, SAFE_TEXT_W, buf,
             i == s_game_sel ? ACCENT : TEXT);
    }

    text(s_font_small, LIST_X, rows_y + n * 64 + 16, SAFE_TEXT_W,
         "↑↓ Select   X Confirm   ○ Back", TEXT_DIM);
}

/* ---------------- Unlock all ---------------- */

static void build_plan(void)
{
    int n = api_order_len();
    int total = api_count();
    int j = 0;

    s_plan_len = 0;
    s_plan_pos = 0;
    s_wait_until = 0;

    if (n > 0) {
        for (int i = 0; i < n && s_plan_len < 512; i++) {
            int id = 0, delay = 0;
            if (api_order_get(i, &id, &delay) != 0)
                continue;
            s_plan_id[s_plan_len] = id;
            s_plan_delay[s_plan_len] = delay;
            s_plan_len++;
        }

        /* Move trophy 0 to the end only if confirmed as Platinum (grade=1). If the grade cannot
           be read (0), treat it as a regular trophy: hidden trophies usually have no grade before
           unlocking, and hidden trophies cannot be Platinum. */
        int plat0 = (api_get_grade(0) == 1);
        if (plat0) {
            for (int i = 0; i < s_plan_len; i++) {
                if (s_plan_id[i] == 0) {
                    int d = s_plan_delay[i];
                    for (int k = i; k < s_plan_len - 1; k++) {
                        s_plan_id[k] = s_plan_id[k + 1];
                        s_plan_delay[k] = s_plan_delay[k + 1];
                    }
                    s_plan_id[s_plan_len - 1] = 0;
                    s_plan_delay[s_plan_len - 1] = d;
                    break;
                }
            }
        }
    } else {
        int plat0 = (api_get_grade(0) == 1);   /* Unknown grade is not treated as Platinum. */
        for (int id = plat0 ? 1 : 0; id < total && j < 500; id++) {
            s_plan_id[j] = id;
            s_plan_delay[j] = 1;
            j++;
        }
        if (plat0) {
            s_plan_id[j] = 0;              /* Platinum last */
            s_plan_delay[j] = 1;
            j++;
        }
        s_plan_len = j;
    }
}

static void auto_tick(void)
{
    if (s_wait_until > now_us())
        return;                       /* Still waiting for this delay; keep drawing the countdown normally. */

    s_wait_until = 0;

    while (s_plan_pos < s_plan_len) {
        int id = s_plan_id[s_plan_pos];
        char name[128];
        int unlocked = 0;
        int rc;

        if (id >= api_count() || api_get(id, name, sizeof(name), &unlocked) != 0) {
            s_plan_pos++;
            continue;
        }

        if (unlocked) {
            s_skip++;
            s_plan_pos++;
            continue;
        }

        s_cur = id;
        rc = api_unlock(id);
        if (rc == 0) {
            s_ok++;
            toast("Unlocked ID %03d: %s", id, name);
            log_line("auto unlock ok id=%d", id);
        } else {
            s_fail++;
            toast("Unlock failed ID %03d: %s (0x%08x)", id, name, (uint32_t)rc);
            log_line("auto unlock fail id=%d rc=0x%08x", id, (uint32_t)rc);
        }

        s_plan_pos++;

        /* Start counting from the end of the unlock action; the delay is the number of seconds in the order file. */
        if (s_plan_pos < s_plan_len) {
            int d = s_plan_delay[s_plan_pos - 1];
            if (d < 0) d = 0;
            if (d > 600) d = 600;
            if (d > 0)
                s_wait_until = now_us() + (uint64_t)d * US_PER_SEC;
        }
        return;
    }

    s_mode = 2;
    log_line("auto done ok=%d skip=%d fail=%d", s_ok, s_skip, s_fail);
}

/* ---------------- Main loop ---------------- */

void ui_run(void)
{
    int pad;
    uint32_t prev = 0;
    int total;                    /* Trophy count changes when switching sets; refresh each frame. */

    if (scePadInit() != 0)
        return;

    pad = scePadOpen(api_user_id(), ORBIS_PAD_PORT_TYPE_STANDARD, 0, NULL);
    if (pad < 0) {
        log_line("scePadOpen failed");
        return;
    }

    s_font_title = font_size(40);
    s_font_row = font_size(28);
    s_font_small = font_size(22);

    if (s_font_title < 0 || s_font_row < 0 || s_font_small < 0) {
        log_line("font_size failed");
        return;
    }

    api_refresh();

    for (;;) {
        OrbisPadData pd;
        uint32_t now = 0, pressed;
        uint64_t t = now_us();

        total = api_count();

        memset(&pd, 0, sizeof(pd));
        if (scePadReadState(pad, &pd) == 0)
            now = pd.buttons;

        pressed = now & ~prev;
        prev = now;

        /* L1 and ○ are rarely detected in the same frame; keep a 1-second (real-time) grace period after releasing L1. */
        if (now & ORBIS_PAD_BUTTON_L1)
            s_l1_until = t + US_PER_SEC;

        /* ○ no longer exits the program: pressing it alone shows a message (the completion screen
           can still return to the list); L1 + ○ unlocks all / stops. Close through the PS menu. */
        if (pressed & ORBIS_PAD_BUTTON_CIRCLE) {
            if (s_mode == 3) {
                /* In the selection panel, ○ means cancel; do not trigger unlock-all or show an exit message. */
                s_mode = 0;
                log_line("game select cancelled");
            } else {
                int combo = (now & ORBIS_PAD_BUTTON_L1) || t < s_l1_until;
                log_line("circle pressed combo=%d mode=%d", combo, s_mode);
                s_l1_until = 0;
                if (combo) {
                    if (s_mode == 0) {
                        s_ok = s_skip = s_fail = 0;
                        build_plan();
                        s_mode = 1;
                        log_line("auto start plan=%d", s_plan_len);
                    } else if (s_mode == 1) {
                        s_mode = 2;
                        log_line("auto stopped pos=%d ok=%d", s_plan_pos, s_ok);
                    } else {
                        s_mode = 0;
                    }
                } else if (s_mode == 2) {
                    s_mode = 0;
                } else {
                    toast("To close the app, press PS button → Close Application");
                    log_line("circle ignored (exit disabled)");
                }
            }
        }

        if (s_mode == 0) {
            if (pressed & ORBIS_PAD_BUTTON_UP) {
                if (s_cur > 0) s_cur--;
            }
            if (pressed & ORBIS_PAD_BUTTON_DOWN) {
                if (s_cur < total - 1) s_cur++;
            }
            /* Use L2/R2 to change pages — L1 is part of the unlock-all combo and cannot be used for paging. */
            if (pressed & ORBIS_PAD_BUTTON_L2)
                s_cur = clamp(s_cur - LIST_ROWS, 0, total - 1);
            if (pressed & ORBIS_PAD_BUTTON_R2)
                s_cur = clamp(s_cur + LIST_ROWS, 0, total - 1);

            if (pressed & ORBIS_PAD_BUTTON_CROSS) {
                char name[128];
                int unlocked = 0;

                if (api_get(s_cur, name, sizeof(name), &unlocked) == 0) {
                    /* Block trophy 0 only when confirmed as Platinum (grade=1); unknown grade
                       (usually a hidden trophy, which cannot be Platinum) is treated as regular
                       and can be unlocked directly with X. */
                    if (s_cur == 0 && !unlocked && api_get_grade(0) == 1) {
                        toast("Trophy 0 is Platinum; use L1+○ Unlock All (it is automatically moved to the end)");
                    } else if (unlocked) {
                        toast("Already unlocked: %s", name);
                    } else {
                        int rc = api_unlock(s_cur);
                        if (rc == 0) {
                            toast("Unlocked ID %03d: %s", s_cur, name);
                            log_line("manual unlock ok id=%d", s_cur);
                        } else if ((uint32_t)rc == 0x8055160d) {
                            toast("This is the Platinum trophy; unlock the other trophies first (0x8055160d)");
                            log_line("manual unlock platinum rejected id=%d", s_cur);
                        } else {
                            toast("Unlock failed ID %03d: %s (0x%08x)", s_cur, name, (uint32_t)rc);
                            log_line("manual unlock fail id=%d rc=0x%08x", s_cur, (uint32_t)rc);
                        }
                    }
                }
            }

            if (pressed & ORBIS_PAD_BUTTON_TRIANGLE) {
                api_refresh();
                toast("Refreshed");
            }

            if ((pressed & ORBIS_PAD_BUTTON_SQUARE) && api_game_count() > 1) {
                s_mode = 3;
                s_game_sel = api_game_cur();
                log_line("game select open count=%d", api_game_count());
            }

        } else if (s_mode == 3) {
            int rc;

            if (pressed & ORBIS_PAD_BUTTON_UP) {
                if (s_game_sel > 0) s_game_sel--;
            }
            if (pressed & ORBIS_PAD_BUTTON_DOWN) {
                if (s_game_sel < api_game_count() - 1) s_game_sel++;
            }
            if (pressed & ORBIS_PAD_BUTTON_SQUARE) {
                s_mode = 0;
                log_line("game select closed by square");
            }
            if (pressed & ORBIS_PAD_BUTTON_CROSS) {
                if (s_game_sel == api_game_cur()) {
                    s_mode = 0;
                } else {
                    /* Re-registration is slow; draw a status frame first so the UI does not look frozen. */
                    gfx_clear(BG);
                    text(s_font_row, LIST_X, 300, SAFE_TEXT_W, "Switching trophy set...", YELLOW);
                    gfx_present();

                    rc = api_switch_game(s_game_sel);
                    if (rc == 0) {
                        s_cur = 0;
                        s_top = 0;
                        s_mode = 0;
                        toast("Switched to trophy set %d / %d, %d trophies total",
                              s_game_sel + 1, api_game_count(), api_count());
                        log_line("game switched ok");
                    } else {
                        toast("Switch failed 0x%08x; this title may not have been launched on the console", (uint32_t)rc);
                        log_line("game switch fail rc=0x%08x", (uint32_t)rc);
                    }
                }
            }

        } else if (s_mode == 1) {
            /* Stop using the L1 + ○ combo above. */
        } else {
            if (pressed & ORBIS_PAD_BUTTON_CROSS)
                s_mode = 0;
        }

        if (s_mode == 1)
            auto_tick();

        if (s_cur < s_top)
            s_top = s_cur;
        if (s_cur >= s_top + LIST_ROWS)
            s_top = s_cur - LIST_ROWS + 1;

        gfx_clear(BG);

        {
            int unlocked_count = 0;

            for (int i = 0; i < total; i++) {
                char nm[128];
                int u = 0;
                if (api_get(i, nm, sizeof(nm), &u) == 0 && u)
                    unlocked_count++;
            }
            draw_header(total, unlocked_count);
        }

        for (int r = 0; r < LIST_ROWS; r++) {
            int id = s_top + r;
            char nm[128];
            char ds[512];
            int u = 0;

            if (id >= total)
                break;

            if (api_get(id, nm, sizeof(nm), &u) != 0)
                continue;

            api_get_desc(id, ds, sizeof(ds));
            draw_row(LIST_TOP + r * ROW_H, id, nm, ds, u,
                     api_get_grade(id), id == s_cur);
        }

        if (s_mode == 1)
            draw_auto_panel();
        else if (s_mode == 2)
            draw_done_panel();
        else if (s_mode == 3)
            draw_game_panel();
        else
            draw_footer();

        draw_toast();
        gfx_present();

        sceKernelUsleep(12000);
    }

    scePadClose(pad);
}
