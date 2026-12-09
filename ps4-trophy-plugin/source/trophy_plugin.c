/*
 * trophy_plugin.c - Unlock trophies inside the game process
 *
 * This is the fundamental difference from a standalone app: GoldHEN injects the plugin into
 * the running game, whose NP Communication ID is already the current game. Therefore,
 * sceNpTrophyUnlockTrophy uses the real system trophy manager — writes TROPUSR.DAT, updates
 * timestamps, and counts toward completion — a "real unlock", not a fake unlock that edits trophy_local.db.
 *
 * Context retrieval: do not create a second trophy context (which may conflict with the game).
 * Instead, hook the game's sceNpTrophyRegisterContext and capture its (context, handle) for reuse.
 *
 * Controls (in game):
 *   L3 + R3   Open / close trophy browser
 *   D-pad up/down  Switch trophies (banner shows current trophy name and status)
 *   X         Unlock current trophy
 *   Triangle  Unlock all
 *   O         Close browser
 */
#include <string.h>
#include <stdio.h>
#include <stdlib.h>
#include <stdbool.h>

#include <orbis/libkernel.h>
#include <orbis/Pad.h>
#include <orbis/UserService.h>
#include <orbis/NpTrophy.h>

#include <Detour.h>

#include "plugin_common.h"
#include "trophy_plugin.h"
#include "unlock_order.h"

/* These button/port constants are enums in orbis/_types/pad.h, not macros.
 * Therefore, #ifdef cannot detect them (it checks macros only); use ORBIS_ names directly. */
typedef OrbisPadData pad_data_t;

#define BTN_CROSS    ORBIS_PAD_BUTTON_CROSS
#define BTN_CIRCLE   ORBIS_PAD_BUTTON_CIRCLE
#define BTN_TRIANGLE ORBIS_PAD_BUTTON_TRIANGLE
#define BTN_SQUARE   ORBIS_PAD_BUTTON_SQUARE
#define BTN_UP       ORBIS_PAD_BUTTON_UP
#define BTN_DOWN     ORBIS_PAD_BUTTON_DOWN
#define BTN_L3       ORBIS_PAD_BUTTON_L3
#define BTN_R3       ORBIS_PAD_BUTTON_R3

#define PAD_PORT_STANDARD ORBIS_PAD_PORT_TYPE_STANDARD

#define TROPHY_MAX_IDS  256
#define PICKER_TIMEOUT_US  (120 * 1000 * 1000)   /* Wait up to 120s for the game to register its context. */
/* ---- Function pointers retrieved from libSceNpTrophy using dlsym ---- */
typedef int32_t (*fn_create_ctx)(int32_t *, int32_t, uint32_t, uint64_t);
typedef int32_t (*fn_create_hdl)(int32_t *);
typedef int32_t (*fn_reg_ctx)(int32_t, int32_t, uint64_t);
typedef int32_t (*fn_get_info)(int32_t, int32_t, int32_t, OrbisNpTrophyDetails *, OrbisNpTrophyData *);
typedef int32_t (*fn_unlock)(int32_t, int32_t, int32_t, int32_t *);

static fn_create_ctx p_CreateContext;
static fn_create_hdl p_CreateHandle;
static fn_reg_ctx  p_RegisterContext;
static fn_get_info p_GetTrophyInfo;
static fn_unlock   p_UnlockTrophy;

static fn_reg_ctx  p_RegisterContextOrig;   /* Detour trampoline */

static int32_t    g_ctx = -1;
static int32_t    g_hdl = -1;
static volatile int g_run;
static Detour     g_detour;

/* Current game's TITLE_ID (CUSAxxxxx), used to find its unlock order file. */
static char       g_tid[16];

/* ---------------- Controller input ----------------
 * Third approach, and the only zero-risk one:
 *   scePadGetHandle() returns the handle already opened by the game; we only read its state.
 * No detour (no game code changes or execution conflicts), no scePadInit,
 * and no scePadOpen (no port contention with the game).
 */
static int g_padHandle = -1;
static volatile uint32_t g_btn;        /* Most recently read button bits */
static volatile int      g_btnReady;   /* Whether a successful read has occurred */

static int pad_acquire(void)
{
    if (g_padHandle >= 0)
        return g_padHandle;

    int ids[4];
    int n = 0;
    int uid = 0;

    if (sceUserServiceGetForegroundUser(&uid) == 0)
        ids[n++] = uid;
    ids[n++] = 0x10000000;
    ids[n++] = 1;
    ids[n++] = 0;

    for (int i = 0; i < n; i++) {
        int h = scePadGetHandle(ids[i], ORBIS_PAD_PORT_TYPE_STANDARD, 0);
        if (h >= 0) {
            g_padHandle = h;
            debug_printf("pad handle acquired: uid=0x%08X handle=0x%08X\n", ids[i], h);
            return h;
        }
    }
    return -1;
}

static void pad_poll(void)
{
    if (pad_acquire() < 0)
        return;

    OrbisPadData pd;
    memset(&pd, 0, sizeof(pd));
    if (scePadReadState(g_padHandle, &pd) == 0) {
        g_btn = pd.buttons;
        g_btnReady = 1;
    }
}

/* ---------------- Context capture ---------------- */

static int32_t RegisterContextHook(int32_t ctx, int32_t hdl, uint64_t unk)
{
    if (g_ctx < 0) {
        g_ctx = ctx;
        g_hdl = hdl;
        debug_printf("captured trophry context: ctx=%d handle=%d\n", ctx, hdl);
    }
    return p_RegisterContextOrig(ctx, hdl, unk);
}

static int resolve_symbols(void)
{
    int res = 0;
    int lib = sceKernelLoadStartModule("libSceNpTrophy.sprx", 0, NULL, 0, NULL, &res);
    if (lib < 0) {
        debug_printf("load libSceNpTrophy failed: 0x%08X\n", lib);
        return -1;
    }

    sceKernelDlsym(lib, "sceNpTrophyCreateContext",   (void **)&p_CreateContext);
    sceKernelDlsym(lib, "sceNpTrophyCreateHandle",    (void **)&p_CreateHandle);
    sceKernelDlsym(lib, "sceNpTrophyRegisterContext", (void **)&p_RegisterContext);
    sceKernelDlsym(lib, "sceNpTrophyGetTrophyInfo",   (void **)&p_GetTrophyInfo);
    sceKernelDlsym(lib, "sceNpTrophyUnlockTrophy",    (void **)&p_UnlockTrophy);

    if (!p_RegisterContext || !p_GetTrophyInfo || !p_UnlockTrophy) {
        debug_printf("dlsym incomplete\n");
        return -1;
    }
    return 0;
}

static void install_capture_hook(void)
{
    Detour_Construct(&g_detour, DetourMode_x64);
    p_RegisterContextOrig = (fn_reg_ctx)Detour_DetourFunction(
        &g_detour, (uint64_t)p_RegisterContext, (void *)RegisterContextHook);
}

/* Tries to get the handle and read one frame, to check whether input is ready. */

/* Fallback if the game does not use trophies or the hook did not fire: create a context. */
static int try_self_context(void)
{
    if (!p_CreateContext || !p_CreateHandle || !p_RegisterContext)
        return -1;

    int32_t ctx = 0, hdl = 0;
    if (p_CreateContext(&ctx, 0, 0, 0) < 0) {
        debug_printf("CreateContext failed\n");
        return -1;
    }
    if (p_CreateHandle(&hdl) < 0) {
        debug_printf("CreateHandle failed\n");
        return -1;
    }
    if (p_RegisterContext(ctx, hdl, 0) < 0) {
        debug_printf("RegisterContext failed\n");
        return -1;
    }

    g_ctx = ctx;
    g_hdl = hdl;
    return 0;
}

/* ---------------- Trophy queries ---------------- */

static int trophy_count(void)
{
    int count = 0, miss = 0;

    for (int id = 0; id < TROPHY_MAX_IDS && miss < 5; id++) {
        OrbisNpTrophyDetails d;
        OrbisNpTrophyData dt;
        memset(&d, 0, sizeof(d));
        memset(&dt, 0, sizeof(dt));
        d.size = sizeof(d);
        dt.size = sizeof(dt);

        int rc = p_GetTrophyInfo(g_ctx, g_hdl, id, &d, &dt);
        if (id == 0)
            debug_printf("GetTrophyInfo(0) -> 0x%08X\n", rc);
        if (rc == 0) {
            count = id + 1;
            miss = 0;
        } else {
            miss++;
        }
    }
    return count;
}

static int trophy_info(int id, char *name, int name_len, int *unlocked)
{
    OrbisNpTrophyDetails d;
    OrbisNpTrophyData dt;
    memset(&d, 0, sizeof(d));
    memset(&dt, 0, sizeof(dt));
    d.size = sizeof(d);
    dt.size = sizeof(dt);

    if (p_GetTrophyInfo(g_ctx, g_hdl, id, &d, &dt) != 0)
        return -1;

    if (name && name_len > 0) {
        strncpy(name, d.TrophyName, (size_t)name_len - 1);
        name[name_len - 1] = '\0';
    }
    if (unlocked)
        *unlocked = dt.IsUnlocked ? 1 : 0;
    return 0;
}

static int unlock_one(int id)
{
    int32_t plat = -1;
    int rc = p_UnlockTrophy(g_ctx, g_hdl, id, &plat);
    debug_printf("unlock id=%d -> 0x%08X (platinum=%d)\n", id, rc, plat);
    return rc;
}

/* ---------------- Interaction ---------------- */

static void show(int id, int count, int idx)
{
    char name[128] = "?";
    int unlocked = 0;

    if (trophy_info(id, name, sizeof(name), &unlocked) != 0) {
        Notify(TEX_ICON_SYSTEM, "[%d/%d] id=%d  no data", idx + 1, count, id);
        return;
    }
    Notify(TEX_ICON_SYSTEM, "[%d/%d] id=%d  %s  %s",
           idx + 1, count, id, name, unlocked ? "UNLOCKED" : "locked");
}

/* Read one frame from the game's own handle before each value retrieval. */
static uint32_t read_buttons(void)
{
    pad_poll();
    return g_btn;
}

/* Returns 1 to exit browser mode. */
static int picker_step(void)
{
    static uint32_t prev;
    static int idx;
    static int count;

    uint32_t btn = read_buttons();
    uint32_t edge = btn & ~prev;
    prev = btn;

    if (edge & (BTN_L3 | BTN_R3)) {
        count = trophy_count();
        idx = 0;
        if (count == 0) {
            Notify(TEX_ICON_SYSTEM, "this game has no trophy set");
        } else {
            show(idx, count, idx);
        }
        return 1;    /* Let the main loop switch modes. */
    }
    return 0;
}

/* ---------------- Unlock all (using the order file) ---------------- */

static void sleep_interruptible(int ms)
{
    while (ms > 0 && g_run) {
        int step = ms > 100 ? 100 : ms;
        sceKernelUsleep(step * 1000);
        ms -= step;
    }
}

/* If an order file exists, follow it: skip already-unlocked trophies, unlock the first locked one
 * immediately, then follow the file's delays.
 * Stop if the game exits (g_run becomes 0); the next unlock-all operation skips already-unlocked
 * trophies and resumes with the remaining ones. */
static void unlock_all(int count)
{
    static int ids[UO_MAX];
    static int delays[UO_MAX];

    int n = uo_load(g_tid, ids, delays, UO_MAX);
    int ok = 0, skipped = 0, bad = 0;

    if (n <= 0) {
        /* No order file → retain original behavior: unlock all in trophy ID order without delays. */
        debug_printf("unlock all: no order file; using default order 0..%d\n", count - 1);
        /* Trophy 0 is Platinum and cannot be unlocked early: unlock 1..count-1 first, then 0. */
        for (int pass = 0; pass < 2 && g_run; pass++) {
            int from = (pass == 0) ? 1 : 0;
            int to = (pass == 0) ? count : 1;
            for (int id = from; id < to && g_run; id++) {
                char nm[128] = "";
                int un = 0;
                if (trophy_info(id, nm, sizeof(nm), &un) == 0 && un) {
                    skipped++;
                    continue;
                }
                if (unlock_one(id) == 0)
                    ok++;
            }
        }
        debug_printf("unlock all(default): ok=%d skipped=%d total=%d run=%d\n",
                     ok, skipped, count, g_run);
        if (g_run)
            Notify(TEX_ICON_SYSTEM, "unlocked %d, already had %d / %d", ok, skipped, count);
        return;
    }

    Notify(TEX_ICON_SYSTEM, "order: %d trophies, start in 1s", n);
    sleep_interruptible(1000);

    for (int i = 0; i < n && g_run; i++) {
        int id = ids[i];
        if (id >= count) {
            bad++;
            continue;
        }

        char nm[128] = "";
        int un = 0;
        if (trophy_info(id, nm, sizeof(nm), &un) == 0 && un) {
            skipped++;
            continue;
        }

        if (unlock_one(id) == 0) {
            ok++;
            Notify(TEX_ICON_SYSTEM, "[%d/%d] id=%d %s", i + 1, n, id, nm);
        }

        sleep_interruptible(delays[i]);
    }

    debug_printf("unlock all(order): ok=%d skipped=%d bad=%d n=%d total=%d run=%d\n",
                 ok, skipped, bad, n, count, g_run);

    if (g_run)
        Notify(TEX_ICON_SYSTEM, "unlocked %d, already had %d / %d", ok, skipped, count);
    else
        debug_printf("interrupted; next run skips unlocked and continues\n");
}

static void browse(int count)
{
    uint32_t prev = 0;
    int idx = 0;
    int active = 1;
    int confirmAll = 0;

    show(idx, count, idx);
    Notify(TEX_ICON_SYSTEM, "X=unlock  Tri=all  Sq=order  O=exit");

    while (g_run && active) {
        uint32_t btn = read_buttons();
        uint32_t edge = btn & ~prev;
        prev = btn;

        if (edge & BTN_DOWN) {
            idx = (idx + 1) % count;
            confirmAll = 0;
            show(idx, count, idx);
        } else if (edge & BTN_UP) {
            idx = (idx - 1 + count) % count;
            confirmAll = 0;
            show(idx, count, idx);
        } else if (edge & BTN_CROSS) {
            confirmAll = 0;

            char nm[128] = "";
            int un = 0;
            if (trophy_info(idx, nm, sizeof(nm), &un) == 0 && un) {
                Notify(TEX_ICON_SYSTEM, "already unlocked: %s", nm);
            } else {
                int rc = unlock_one(idx);
                if (rc == 0)
                    Notify(TEX_ICON_SYSTEM, "unlocked: %s", nm);
                else
                    Notify(TEX_ICON_SYSTEM, "unlock failed: 0x%08X", rc);
                show(idx, count, idx);
            }
        } else if (edge & BTN_TRIANGLE) {
            if (!confirmAll) {
                /* Unlocking all is irreversible (cannot be undone after sync); require two presses. */
                confirmAll = 1;
                Notify(TEX_ICON_SYSTEM, "unlock ALL %d trophies? press Triangle again", count);
            } else {
                unlock_all(count);
                active = 0;
            }
        } else if (edge & BTN_SQUARE) {
            /* Generate this game's order file, then edit it on a computer over FTP. */
            confirmAll = 0;
            int rc = uo_write_template(g_tid, count, 1500);
            if (rc == 0)
                Notify(TEX_ICON_SYSTEM, "order created: trophy_order_%s.csv", g_tid);
            else if (rc == 1)
                Notify(TEX_ICON_SYSTEM, "order exists: trophy_order_%s.csv", g_tid);
            else
                Notify(TEX_ICON_SYSTEM, "cannot write order file");
        } else if (edge & BTN_CIRCLE) {
            active = 0;
        }

        sceKernelUsleep(50000);
    }
}

/* ---------------- Main thread ---------------- */
/* Configuration file /data/GoldHEN/trophy_unlocker.cfg
 *   enable=0        Load the plugin and write logs only; do nothing (to check whether a freeze is caused by the plugin).
 *   selfcontext=1   Create a context if the game's trophy context was not captured (risky; disabled by default). */
#define CFG_PATH "/data/GoldHEN/trophy_unlocker.cfg"

static int g_enable  = 1;
static int g_selfctx = 0;

static void load_cfg(void)
{
    FILE *f = fopen(CFG_PATH, "r");
    if (!f) {
        FILE *w = fopen(CFG_PATH, "w");
        if (w) {
            fputs("# enable=0 -> Log only; do not perform any operations (for diagnosing freezes).\n"
                  "# selfcontext=1 -> Create a context if the game's context is not captured (risky).\n"
                  "enable=1\nselfcontext=0\n", w);
            fclose(w);
        }
        debug_printf("cfg created: enable=1 selfcontext=0\n");
        return;
    }

    char line[128];
    while (fgets(line, sizeof(line), f)) {
        if (line[0] == '#' || line[0] == '\n' || line[0] == '\r')
            continue;
        if (!strncmp(line, "enable=", 7))
            g_enable = atoi(line + 7);
        else if (!strncmp(line, "selfcontext=", 12))
            g_selfctx = atoi(line + 12);
    }
    fclose(f);
    debug_printf("cfg: enable=%d selfcontext=%d\n", g_enable, g_selfctx);
}

static void *worker(void *arg)
{
    (void)arg;

    load_cfg();
    if (!g_enable) {
        debug_printf("disabled by cfg, worker exits\n");
        return NULL;
    }

    if (resolve_symbols() < 0) {
        Notify(TEX_ICON_SYSTEM, "trophy plugin: libSceNpTrophy not found");
        return NULL;
    }
    install_capture_hook();

    /* Wait for the game to register its trophy context. */
    for (int waited = 0; waited < PICKER_TIMEOUT_US && g_ctx < 0 && g_run; waited += 200000)
        sceKernelUsleep(200000);

    if (g_ctx < 0 && (!g_selfctx || try_self_context() < 0)) {
        Notify(TEX_ICON_SYSTEM, "trophy plugin: no trophy context");
        debug_printf("no trophy context available (selfcontext=%d)\n", g_selfctx);
        return NULL;
    }

    debug_printf("ready: ctx=%d handle=%d\n", g_ctx, g_hdl);

    /* Get TITLE_ID from the game's param.sfo to find /data/GoldHEN/trophy_unlocker/<TID>.csv. */
    if (uo_title_id(g_tid, (int)sizeof(g_tid)) != 0)
        debug_printf("Could not get TITLE_ID; order file unavailable, using default unlock order\n");

    /* Wait for the system to mount the trophy set before counting; too early returns 0. */
    sceKernelUsleep(1000000);
    int n = trophy_count();
    debug_printf("trophy count=%d\n", n);
    Notify(TEX_ICON_SYSTEM, "Trophy Unlocker ready: %d trophies, L3/R3", n);

    /* Input: get the handle already opened by the game. Games often begin reading controller
     * input only after the logo / cutscene / title screen, so wait up to 5 minutes. If no handle
     * is found, remain resident; never exit or affect the game itself. */
    for (int sec = 0; sec < 300 && g_run && !g_btnReady; sec++) {
        pad_poll();
        if (sec == 15)
            Notify(TEX_ICON_SYSTEM, "trophy plugin: waiting for input...");
        sceKernelUsleep(1000000);
    }

    if (!g_btnReady)
        debug_printf("no input: scePadGetHandle failed (handle=%d)\n", g_padHandle);
    else
        debug_printf("input ready: handle=0x%08X\n", g_padHandle);

    while (g_run) {
        if (picker_step()) {
            int count = trophy_count();
            if (count > 0)
                browse(count);
        }
        sceKernelUsleep(50000);
    }

    /* The game opened this handle; do not close it, or the game's input will also break. */
    g_padHandle = -1;
    Detour_RestoreFunction(&g_detour);
    Detour_Destroy(&g_detour);
    return NULL;
}

int trophy_plugin_start(void)
{
    g_run = 1;

    /* Use scePthreadCreate: the PS4 pthread implementation is in libkernel and is the standard
     * way for this ecosystem (Apollo, GoldHEN plugins) to create background threads.
     * sceKernelCreateThread is not in the libkernel stub, so linking would fail. */
    OrbisPthread tid;
    int rc = scePthreadCreate(&tid, NULL, worker, NULL, "trophy_worker");
    if (rc != 0) {
        debug_printf("scePthreadCreate failed: 0x%08X\n", rc);
        return -1;
    }
    return 0;
}

void trophy_plugin_stop(void)
{
    g_run = 0;
}
