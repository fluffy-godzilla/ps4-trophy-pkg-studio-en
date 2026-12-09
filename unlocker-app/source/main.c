/*
 * Trophy Unlocker (standalone PKG version with UI)
 *
 * On launch, calls sceNpTrophyCreateContext / UnlockTrophy through the system trophy manager
 * (a real unlock, not a fake unlock that only changes local display as in Apollo).
 *
 * UI: press X to unlock the selected trophy; L1 + ○ unlocks all (follows the order file with progress and countdown).
 *
 * Order file: /app0/trophy_order.csv (included by PkgStudio during packaging)
 *   One entry per line: trophy ID,delay in seconds    # comment
 *   If absent → default order (1..N-1, trophy 0 last if confirmed as Platinum), 1-second interval
 *
 * Log: /data/trophy_unlocker.log (falls back to /user/data if unwritable)
 *
 * Call sequence follows the official OpenOrbis samples/trophies:
 *   Initialize UserService → get user → load NP_TROPHY sysmodule →
 *   CreateContext → CreateHandle → RegisterContext
 */
#include <stdarg.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <fcntl.h>

#include <orbis/libkernel.h>
#include <orbis/Sysmodule.h>
#include <orbis/UserService.h>
#include <orbis/NpTrophy.h>
#include <orbis/SystemService.h>

#include "gfx.h"
#include "font.h"
#include "log.h"
#include "ui.h"

#define LOG_PATH "/data/trophy_unlocker.log"
#define LOG_PATH2 "/user/data/trophy_unlocker.log"
#define ORDER_PATH "/app0/trophy_order.csv"
#define ORDER_PATH2 "/app0/sce_sys/trophy_order.csv"
#define FONT_PATH "/app0/font.ttf"
#define GAMES_PATH "/app0/games.csv"
#define NPBIND_PATH "/app0/sce_sys/npbind.dat"
#define NPBIND_PATH2 "/app0/npbind.dat"
#define MAX_TROPHIES 512
#define MAX_ORDER 512
#define MAX_GAMES 8
#define DEFAULT_DELAY_SEC 1
#define FAIL_HOLD_SEC 10

/* npbind.dat can contain multiple NPCOMMIDs (collection games such as the Uncharted trilogy).
   Each block is 384B; +16 in each block is the ASCII digit for NP Service Label.
   This is the third argument to sceNpTrophyCreateContext: hard-coding 0 makes collections with
   label=1/2/3 consistently return 0x80551626 (a nonexistent service label was requested). */
typedef struct {
    uint32_t label;          /* Numeric value: '3' -> 3 */
    uint32_t label_ascii;    /* Fallback: try 0x33 in case the API expects ASCII */
    char     commid[16];     /* NPWRxxxxx_00, used by the UI to distinguish titles */
    int32_t  ctx;            /* Context saved after successful registration and reused when switching */
    int32_t  hdl;
    uint32_t active_label;   /* Label that was actually registered (may not be the first candidate) */
    int      ready;
} np_game_t;

static np_game_t g_games[MAX_GAMES];
static int       g_game_count;
static int       g_game_cur;
static uint32_t  g_label;
static int       g_probe;        /* Automatically probes labels at startup if neither manifest nor npbind can be read */

static int32_t g_ctx = -1;
static int32_t g_hdl = -1;
static int g_uid;

/* Trophy cache: GetTrophyInfo is a system call and must never be called every frame. */
static char    g_name[MAX_TROPHIES][128];
static char    g_desc[MAX_TROPHIES][512];   /* TrophyDetails: trophy description */
static uint8_t g_unlocked[MAX_TROPHIES];
static uint8_t g_grade[MAX_TROPHIES];       /* 1=Platinum, 2=Gold, 3=Silver, 4=Bronze, 0=unknown */
static int     g_count;
static int     s_boot_font = -1;   /* Startup-screen font slot; also used for failure messages */

static int g_order_id[MAX_ORDER];
static int g_order_delay[MAX_ORDER];
static int g_order_len;

/* ---------------- Logging ---------------- */

static int g_logfd = -1;

void log_open(void)
{
    g_logfd = sceKernelOpen(LOG_PATH, O_WRONLY | O_CREAT | O_APPEND, 0777);
    if (g_logfd < 0)
        g_logfd = sceKernelOpen(LOG_PATH2, O_WRONLY | O_CREAT | O_APPEND, 0777);
}

void log_str(const char *s)
{
    if (g_logfd < 0 || !s)
        return;
    sceKernelWrite(g_logfd, s, (size_t)strlen(s));
    /* Flush each line immediately so the last line identifies the crash instead of losing clues in a buffer. */
    sceKernelFsync(g_logfd);
}

void log_int(const char *label, int v)
{
    char buf[80];
    char num[16];
    int n = 0, i = 0;

    if (v < 0) {
        num[n++] = '-';
        v = -v;
    }
    if (v == 0)
        num[n++] = '0';
    while (v > 0 && n < 15) {
        num[n++] = (char)('0' + (v % 10));
        v /= 10;
    }

    while (label[i] && i < 40)
        buf[i] = label[i], i++;
    for (int k = n - 1; k >= 0; k--)
        buf[i++] = num[k];
    buf[i++] = '\n';
    buf[i] = 0;

    log_str(buf);
}

void log_hex(const char *label, uint32_t v)
{
    static const char *H = "0123456789abcdef";
    char buf[80];
    int i = 0;

    while (label[i] && i < 40)
        buf[i] = label[i], i++;
    buf[i++] = '0';
    buf[i++] = 'x';
    for (int shift = 28; shift >= 0; shift -= 4)
        buf[i++] = H[(v >> shift) & 0xF];
    buf[i++] = '\n';
    buf[i] = 0;

    log_str(buf);
}

void log_line(const char *fmt, ...)
{
    char buf[256];
    va_list ap;

    va_start(ap, fmt);
    vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);

    log_str(buf);
    log_str("\n");
    if (g_logfd >= 0)
        sceKernelFsync(g_logfd);
}

static void boot_frame(const char *msg, int slot);

/* A PS4 big app **must not return from main**.
   Logs showed all cleanup completed and reached === end ===, yet the user still saw
   CE-34878-0 during exit. The crash occurred in libc exit / kernel process reclamation, not our code.
   The official OpenOrbis samples/trophies therefore end with a for(;;) loop and never return.

   The correct exit method is to ask the shell to close the app:
       sceSystemServiceKillApp(appid, -1, 0, 0)
   The final 0 = core_dump=0, so no crash report is generated (same call used by hbldr / Itemzflow).
   KillApp is asynchronous; never return after calling it, or execution will reach libc exit again.

   bye_line != NULL: render a farewell frame before exit; NULL: keep the current screen (error message). */
static void app_exit(const char *bye_line)
{
    if (bye_line && s_boot_font >= 0)
        boot_frame(bye_line, s_boot_font);

    /* After unlocking trophies, the trophy service is still writing asynchronously; allow it to finish before exit. */
    log_str("exit: drain trophy service\n");
    sceKernelUsleep(1500000);

    log_str("=== end ===\n");
    if (g_logfd >= 0)
        sceKernelFsync(g_logfd);

    int32_t appid = sceSystemServiceGetAppIdOfBigApp();
    log_int("big app id ", (int)appid);

    if (appid > 0) {
        int r = sceSystemServiceKillApp((uint32_t)appid, -1, 0, 0);
        log_hex("KillApp ", (uint32_t)r);
        sceKernelSleep(3);              /* Wait for the shell to handle the close request. */
    } else {
        log_str("KillApp skipped (no app id)\n");
    }

    /* If the system did not close the app, do not return or clear the screen. Keep the message
       visible and let the user choose "Close Application" in the PS menu; this path is also safe. */
    if (s_boot_font >= 0)
        boot_frame("Trophy Unlocker  Press PS button → Close Application", s_boot_font);
    log_str("exit: waiting for user close\n");
    if (g_logfd >= 0)
        sceKernelFsync(g_logfd);

    for (;;)
        sceKernelSleep(1);
}

/* All failure paths must call app_exit; they must not return. */
static void hold_and_exit(const char *msg)
{
    if (msg && s_boot_font >= 0)
        boot_frame(msg, s_boot_font);
    if (g_logfd >= 0)
        sceKernelFsync(g_logfd);
    sceKernelSleep(FAIL_HOLD_SEC);
    log_str("=== end (failed) ===\n");
    app_exit(NULL);                     /* Does not return. */
}

/* Trophy context/handle are created as a pair. The third argument is NP Service Label and must
   match a label in npbind; otherwise RegisterContext is rejected. */
static int create_pair(int uid, uint32_t label)
{
    int r;

    g_ctx = -1;
    g_hdl = -1;

    r = sceNpTrophyCreateContext(&g_ctx, uid, label, 0);
    log_hex("CreateContext ", (uint32_t)r);
    if (r != 0)
        return r;

    r = sceNpTrophyCreateHandle(&g_hdl);
    log_hex("CreateHandle ", (uint32_t)r);
    if (r != 0)
        g_hdl = -1;
    return r;
}

static void destroy_pair(void)
{
    if (g_hdl >= 0) {
        sceNpTrophyDestroyHandle(g_hdl);
        g_hdl = -1;
    }
    if (g_ctx >= 0) {
        sceNpTrophyDestroyContext(g_ctx);
        g_ctx = -1;
    }
}

/* ---------------- Order file ---------------- */

static int read_all(const char *path, char *buf, int cap)
{
    int fd = sceKernelOpen(path, O_RDONLY, 0);
    int total = 0;

    if (fd < 0) {
        /* Log the actual error code: npbind.dat is a protected system file and open fails in a big app. */
        log_str("open fail: ");
        log_str(path);
        log_str(" -> ");
        log_hex("", (uint32_t)fd);
        return -1;
    }

    while (total < cap - 1) {
        long n = sceKernelRead(fd, buf + total, (size_t)(cap - 1 - total));
        if (n <= 0)
            break;
        total += (int)n;
    }
    buf[total] = 0;
    sceKernelClose(fd);
    return total;
}

static int atoi_simple(const char *p)
{
    int v = 0, neg = 0;

    while (*p == ' ' || *p == '\t')
        p++;
    if (*p == '-') {
        neg = 1;
        p++;
    }
    while (*p >= '0' && *p <= '9') {
        v = v * 10 + (*p - '0');
        p++;
    }
    return neg ? -v : v;
}

static void load_order(void)
{
    static char buf[8192];
    int got = read_all(ORDER_PATH, buf, sizeof(buf));
    char *p = buf;

    g_order_len = 0;

    if (got < 0)
        got = read_all(ORDER_PATH2, buf, sizeof(buf));

    if (got < 0) {
        log_str("order: trophy_order.csv missing from package; using default order\n");
        return;
    }

    while (*p && g_order_len < MAX_ORDER) {
        char *line = p;
        char *s;
        int id, delay;

        while (*p && *p != '\n')
            p++;
        if (*p == '\n')
            *p++ = 0;

        s = line;
        while (*s == ' ' || *s == '\t')
            s++;
        if (*s == '#' || *s == 0 || *s == '\r')
            continue;

        id = atoi_simple(s);
        delay = DEFAULT_DELAY_SEC;

        {
            char *comma = strchr(s, ',');
            if (comma)
                delay = atoi_simple(comma + 1);
        }

        if (id < 0 || id > 4095)
            continue;
        if (delay < 0)
            delay = 0;
        if (delay > 600)
            delay = 600;

        g_order_id[g_order_len] = id;
        g_order_delay[g_order_len] = delay;
        g_order_len++;
    }

    log_int("order entries ", g_order_len);
}

/* ---------------- Parsing multiple trophy sets from npbind ---------------- */
/* Observed format (CUSA01399 / CUSA00066 / CUSA02104):
     0x00..0x83  Header; big-endian block count (1 / 2 / 3) at 0x1C
     From 0x84    384B per block: +0 = "NPWRxxxxx_00", +12 = 00 11 00 0c,
                  +16 = ASCII digit for service label ('0' / '1' / '2' / '3')
     Final 16B    Checksum; not part of a block
   Regular games have one block with label='0'; the Uncharted trilogy uses '1'/'2'/'3' (no 0). */
/* Prefer /app0/games.csv generated by the packager.
   npbind.dat is a protected system file: gp4 places it in sce_sys/, readable by the system
   trophy service, but open("/app0/sce_sys/npbind.dat") fails at runtime in a big app (observed
   with the package tested at 17:41). PkgStudio therefore writes label + NPCOMMID as plain text
   in the app0 root during packaging. */
static int parse_games_csv(void)
{
    static char buf[2048];
    int got = read_all(GAMES_PATH, buf, sizeof(buf));
    char *p = buf;
    int n = 0;

    if (got < 0)
        return 0;

    while (*p && n < MAX_GAMES) {
        char *line = p, *c1, *c2;
        int label, ascii, i;

        while (*p && *p != '\n')
            p++;
        if (*p == '\n')
            *p++ = 0;
        for (i = 0; line[i]; i++) {
            if (line[i] == '\r') {
                line[i] = 0;
                break;
            }
        }

        if (line[0] == '#' || line[0] == 0)
            continue;
        c1 = strchr(line, ',');
        if (!c1)
            continue;
        c2 = strchr(c1 + 1, ',');
        if (!c2)
            continue;

        label = atoi_simple(line);
        ascii = atoi_simple(c1 + 1);
        if (label < 0 || label > 255 || ascii < 0 || ascii > 255)
            continue;

        memset(&g_games[n], 0, sizeof(g_games[0]));
        g_games[n].label = (uint32_t)label;
        g_games[n].label_ascii = (uint32_t)ascii;
        g_games[n].ctx = -1;
        g_games[n].hdl = -1;
        strncpy(g_games[n].commid, c2 + 1, sizeof(g_games[0].commid) - 1);
        g_games[n].commid[sizeof(g_games[0].commid) - 1] = 0;
        n++;
    }

    return n;
}

/* Observed format (CUSA01399 / CUSA00066 / CUSA02104):
     0x00..0x83  Header; big-endian block count (1 / 2 / 3) at 0x1C
     From 0x84    384B per block: +0 = "NPWRxxxxx_00", +12 = 00 11 00 0c,
                  +16 = ASCII digit for service label ('0' / '1' / '2' / '3')
     Final 16B    Checksum; not part of a block
   Regular games have one block with label='0'; the Uncharted trilogy uses '1'/'2'/'3' (no 0). */
static void parse_npbind(void)
{
    static unsigned char buf[8192];
    int got;
    int blocks = 0;
    int n;

    g_game_count = 0;
    g_game_cur = 0;
    g_label = 0;
    g_probe = 0;

    n = parse_games_csv();
    if (n > 0) {
        g_game_count = n;
        log_int("games.csv games ", n);
        for (int i = 0; i < n; i++)
            log_line("game %d = %s label=%u ascii=0x%02x", i,
                     g_games[i].commid, (unsigned)g_games[i].label,
                     (unsigned)g_games[i].label_ascii);
        return;
    }

    log_str("games.csv unreadable; falling back to parsing npbind.dat\n");
    got = read_all(NPBIND_PATH, (char *)buf, sizeof(buf));
    if (got < 0)
        got = read_all(NPBIND_PATH2, (char *)buf, sizeof(buf));

    if (got >= 148) {
        blocks = ((int)buf[28] << 24) | ((int)buf[29] << 16) |
                 ((int)buf[30] << 8) | (int)buf[31];
        if (blocks < 1 || blocks > MAX_GAMES)
            blocks = 1;

        for (int i = 0; i < blocks && g_game_count < MAX_GAMES; i++) {
            int off = 132 + i * 384;
            unsigned char c;
            uint32_t lab;

            if (off + 17 > got)
                break;
            if (memcmp(buf + off, "NPWR", 4) != 0)
                continue;

            c = buf[off + 16];
            lab = (c >= '0' && c <= '9') ? (uint32_t)(c - '0') : (uint32_t)i;

            memset(&g_games[g_game_count], 0, sizeof(g_games[0]));
            g_games[g_game_count].label = lab;
            g_games[g_game_count].label_ascii = (uint32_t)c;
            g_games[g_game_count].ctx = -1;
            g_games[g_game_count].hdl = -1;
            memcpy(g_games[g_game_count].commid, buf + off, 12);
            g_game_count++;
            log_line("npbind game %d = %s label=%u ascii=0x%02x",
                     g_game_count - 1, g_games[g_game_count - 1].commid,
                     (unsigned)lab, (unsigned)c);
        }
    } else {
        log_str("npbind: file could not be read\n");
    }

    if (g_game_count == 0) {
        /* Neither source can be read (legacy package / minimal template), so labels are unknown.
           At startup, register_game probes 0..5 and their ASCII values, using the first that
           registers successfully. The UI shows a single trophy set instead of getting stuck
           with hard-coded label 0. */
        memset(&g_games[0], 0, sizeof(g_games[0]));
        strcpy(g_games[0].commid, "auto");
        g_games[0].label_ascii = '0';
        g_games[0].ctx = -1;
        g_games[0].hdl = -1;
        g_game_count = 1;
        g_probe = 1;
        log_str("Manifest and npbind unreadable; probing service labels automatically at startup\n");
    }

    log_int("npbind games ", g_game_count);
}

/* ---------------- Trophy API (used by the UI) ---------------- */

int api_count(void)
{
    return g_count;
}

int api_user_id(void)
{
    return g_uid;
}

int api_order_len(void)
{
    return g_order_len;
}

int api_order_get(int i, int *id, int *delay_sec)
{
    if (i < 0 || i >= g_order_len)
        return -1;

    if (id)
        *id = g_order_id[i];
    if (delay_sec)
        *delay_sec = g_order_delay[i];
    return 0;
}

static int get_info(int id, OrbisNpTrophyDetails *d, OrbisNpTrophyData *dt)
{
    memset(d, 0, sizeof(*d));
    memset(dt, 0, sizeof(*dt));
    d->size = sizeof(*d);
    dt->size = sizeof(*dt);

    return sceNpTrophyGetTrophyInfo(g_ctx, g_hdl, id, d, dt);
}

void api_refresh(void)
{
    for (int id = 0; id < g_count; id++) {
        OrbisNpTrophyDetails d;
        OrbisNpTrophyData dt;

        if (get_info(id, &d, &dt) != 0) {
            g_name[id][0] = 0;
            g_desc[id][0] = 0;
            g_unlocked[id] = 0;
            g_grade[id] = 0;
            continue;
        }

        /* OpenOrbis' OrbisNpTrophyDetails has no named grade field.
           Testing identified Unk00 as the likely field (1 Platinum / 2 Gold / 3 Silver /
           4 Bronze, matching tbl_trophy_flag.grade in the trophy database).
           Raw values for the first few trophies are logged to verify the field offset. */
        g_grade[id] = (uint8_t)(d.Unk00 > 0 && d.Unk00 < 256 ? d.Unk00 : 0);
        if (id < 8)
            log_line("grade probe id=%d unk00=%d unk01=%d hidden=%d name=%s",
                     id, (int)d.Unk00, (int)d.Unk01, (int)d.HiddenFromView, d.TrophyName);

        d.TrophyName[sizeof(d.TrophyName) - 1] = 0;
        strncpy(g_name[id], d.TrophyName, sizeof(g_name[id]) - 1);
        g_name[id][sizeof(g_name[id]) - 1] = 0;

        /* Descriptions often contain line breaks, but the UI uses one line of text; convert them to spaces. */
        d.TrophyDetails[sizeof(d.TrophyDetails) - 1] = 0;
        for (size_t j = 0; j < sizeof(g_desc[id]) - 1; j++) {
            char c = d.TrophyDetails[j];
            g_desc[id][j] = (c == '\r' || c == '\n' || c == '\t') ? ' ' : c;
            if (!c)
                break;
        }
        g_desc[id][sizeof(g_desc[id]) - 1] = 0;
        /* If truncation falls in the middle of a multibyte character, back up to a UTF-8 boundary. */
        for (size_t j = sizeof(g_desc[id]) - 1; j > 0; j--) {
            unsigned char c = (unsigned char)g_desc[id][j];
            if ((c & 0xC0) != 0x80) {
                g_desc[id][j] = 0;
                break;
            }
        }

        g_unlocked[id] = dt.IsUnlocked ? 1 : 0;
    }
}

int api_get(int id, char *name, int cap, int *unlocked)
{
    if (id < 0 || id >= g_count)
        return -1;

    if (name && cap > 0) {
        strncpy(name, g_name[id], (size_t)cap - 1);
        name[cap - 1] = 0;
    }
    if (unlocked)
        *unlocked = g_unlocked[id];

    return 0;
}

int api_get_desc(int id, char *desc, int cap)
{
    if (id < 0 || id >= g_count)
        return -1;

    if (desc && cap > 0) {
        strncpy(desc, g_desc[id], (size_t)cap - 1);
        desc[cap - 1] = 0;
    }
    return 0;
}

int api_get_grade(int id)
{
    if (id < 0 || id >= g_count)
        return -1;
    return g_grade[id];
}

int api_unlock(int id)
{
    int plat = -1;
    int rc;

    if (id < 0 || id >= g_count)
        return -1;

    rc = sceNpTrophyUnlockTrophy(g_ctx, g_hdl, id, &plat);
    if (rc == 0)
        g_unlocked[id] = 1;

    return rc;
}

/* ---------------- Trophy-set registration / switching ---------------- */

static void recount_trophies(void)
{
    int count = 0, miss = 0;

    for (int id = 0; id < MAX_TROPHIES && miss < 5; id++) {
        OrbisNpTrophyDetails d;
        OrbisNpTrophyData dt;

        if (get_info(id, &d, &dt) == 0) {
            count = id + 1;
            miss = 0;
        } else {
            miss++;
        }
    }

    g_count = count;
    log_int("trophy count ", g_count);
}

/* Creates a context/handle pair for a label and registers it.
   Success: deliberately keeps the old context (destroying it after RegisterContext risks a crash),
            lets the system reclaim it when the process exits, and updates the global handles.
   Failure: destroys the newly created, unregistered pair and restores the previous handles. */
static int try_label(uint32_t label)
{
    int32_t old_ctx = g_ctx, old_hdl = g_hdl;
    int rc;

    log_hex("label try ", label);
    rc = create_pair(g_uid, label);
    if (rc == 0)
        rc = sceNpTrophyRegisterContext(g_ctx, g_hdl, 0);
    log_hex("  RegisterContext ", (uint32_t)rc);

    if (rc != 0) {
        destroy_pair();
        g_ctx = old_ctx;
        g_hdl = old_hdl;
        return rc;
    }

    g_label = label;
    return 0;
}

/* Registers trophy set idx.
   The official meaning of label is undocumented. Try numeric values (1/2/3), then ASCII values
   (0x31...) and 0; use whichever succeeds and log the successful label.
   verbose=1 means startup registration (keep 6 retries for intermittent 0x805516f4). */
static int register_game(int idx, int verbose)
{
    uint32_t cand[16];
    int nc = 0, last = -1;
    char msg[192];

    if (idx < 0 || idx >= g_game_count)
        return -1;

    /* Reuse the context/handle pair for an already registered trophy set; do not create another.
       The PS4 allows only one context per service label; switching back and calling CreateContext
       again returns 0x80551613 (testing showed that after 1→2→3, switching back to 1 always fails). */
    if (g_games[idx].ready) {
        g_ctx = g_games[idx].ctx;
        g_hdl = g_games[idx].hdl;
        g_label = g_games[idx].active_label;
        g_game_cur = idx;
        log_int("reuse game ", idx);
        log_hex("reuse label ", g_label);
        return 0;
    }

    if (g_probe && verbose) {
        /* No manifest is available: probe common labels (numeric 0..5 + corresponding ASCII values)
           in order and use the first successful registration. This is done only at startup;
           switching still uses the normal candidates. */
        for (uint32_t l = 0; l < 6; l++)
            cand[nc++] = l;
        for (uint32_t l = 0; l < 6; l++)
            cand[nc++] = (uint32_t)('0' + l);
        log_str("probe: no manifest; trying service labels sequentially\n");
    } else {
        cand[nc++] = g_games[idx].label;
        if (g_games[idx].label_ascii != cand[0])
            cand[nc++] = g_games[idx].label_ascii;
        if (cand[0] != 0 && g_games[idx].label_ascii != 0)
            cand[nc++] = 0;
    }

    for (int c = 0; c < nc; c++) {
        int tries = (c == 0 && verbose && !g_probe) ? 6 : 1;

        for (int a = 1; a <= tries; a++) {
            last = try_label(cand[c]);
            if (last == 0) {
                g_game_cur = idx;
                g_games[idx].ctx = g_ctx;
                g_games[idx].hdl = g_hdl;
                g_games[idx].active_label = g_label;
                g_games[idx].ready = 1;
                log_int("active game ", idx);
                log_hex("active label ", g_label);
                log_int("saved ctx ", g_ctx);
                return 0;
            }

            log_int("register retry ", a);
            if (verbose) {
                snprintf(msg, sizeof(msg),
                         "Trophy Unlocker  Trophy service not ready 0x%08x, retry %d/%d...",
                         (uint32_t)last, a + 1, tries);
                boot_frame(msg, s_boot_font);
            }
            sceKernelUsleep(a < 3 ? 700000 : 1500000);
        }
    }

    return last ? last : -1;
}

int api_game_count(void)
{
    return g_game_count;
}

int api_game_cur(void)
{
    return g_game_cur;
}

int api_game_info(int idx, char *commid, int cap, uint32_t *label)
{
    if (idx < 0 || idx >= g_game_count)
        return -1;

    if (commid && cap > 0) {
        strncpy(commid, g_games[idx].commid, (size_t)cap - 1);
        commid[cap - 1] = 0;
    }
    if (label)
        *label = g_games[idx].label;
    return 0;
}

/* Called when another trophy set is selected in the UI: register again, recount trophies, and
   refresh the name cache. On failure, try_label has restored the previous handles and the UI
   remains usable. */
int api_switch_game(int idx)
{
    int rc;

    if (idx < 0 || idx >= g_game_count || idx == g_game_cur)
        return -1;

    log_int("switch to game ", idx);
    rc = register_game(idx, 0);
    if (rc != 0) {
        log_hex("switch failed ", (uint32_t)rc);
        return rc;
    }

    recount_trophies();
    api_refresh();
    log_int("switch ok trophies ", g_count);
    return 0;
}

/* ---------------- Startup ---------------- */

#define BOOT_BG   (0x80000000u | (16u << 16) | (18u << 8) | 24u)
#define BOOT_FG   (0x80000000u | (232u << 16) | (236u << 8) | 244u)
#define BOOT_BAR  (0x80000000u | (64u << 16) | (156u << 8) | 255u)

/* Replace the system screen during startup; refresh it before any later long operation. */
static void boot_frame(const char *msg, int slot)
{
    gfx_clear(BOOT_BG);
    gfx_fill(0, 0, GFX_WIDTH, 10, BOOT_BAR);
    if (slot >= 0 && msg)
        font_draw_fit(slot, 120, 120, GFX_WIDTH - 240, msg, BOOT_FG);
    gfx_present();
}

int main(void)
{
    int rc;
    int uid = 0;

    log_open();
    log_str("=== trophy unlocker (pkg) start ===\n");
    if (g_logfd < 0) {
        hold_and_exit("Cannot write log to /data");
        return 1;
    }

    /* 0. Take over the display immediately — this must happen before any slow operations.
       This pkg includes the game's trophy00.trp, so the PS4 first shows the trophy startup
       screen. If the app does not call HideSplashScreen and delays its first frame, the system
       screen stays on top; the user sees "stuck on trophy screen, UI never appears", and the
       system eventually reports startup timeout CE-34878-0. */
    rc = gfx_init();
    log_hex("gfx_init ", (uint32_t)rc);
    if (rc != 0) {
        hold_and_exit("Display initialization failed; cannot start");
        return 1;
    }

    boot_frame(NULL, -1);                  /* First frame: solid color, replacing the system screen. */
    log_str("first frame submitted\n");

    /* Notify the system to hide the splash only after VideoOut is open and the first frame submitted; reversing the order has no effect. */
    rc = sceSystemServiceHideSplashScreen();
    log_hex("HideSplashScreen ", (uint32_t)rc);

    rc = font_init(FONT_PATH);
    log_hex("font_init ", (uint32_t)rc);
    if (rc != 0) {
        log_str("Failed to load font (/app0/font.ttf)\n");
        hold_and_exit("Failed to load font: font.ttf is missing from the package");
        return 1;
    }
    s_boot_font = font_size(40);
    log_int("boot font slot ", s_boot_font);
    boot_frame("Trophy Unlocker  Reading trophies...", s_boot_font);

    /* 1. UserService */
    rc = sceUserServiceInitialize(NULL);
    log_hex("sceUserServiceInitialize ", (uint32_t)rc);

    rc = sceUserServiceGetInitialUser(&uid);
    log_hex("GetInitialUser ", (uint32_t)rc);

    if (uid <= 0) {
        uid = 0;
        rc = sceUserServiceGetForegroundUser(&uid);
        log_hex("GetForegroundUser ", (uint32_t)rc);
    }

    if (uid <= 0) {
        OrbisUserServiceLoginUserIdList list;

        memset(&list, 0, sizeof(list));
        rc = sceUserServiceGetLoginUserIdList(&list);
        log_hex("GetLoginUserIdList ", (uint32_t)rc);

        for (int i = 0; i < ORBIS_USER_SERVICE_MAX_LOGIN_USERS; i++) {
            if (list.userId[i] > 0) {
                uid = list.userId[i];
                break;
            }
        }
    }

    log_int("user id ", uid);
    if (uid <= 0) {
        log_str("Could not get user; aborting\n");
        hold_and_exit("Could not get signed-in user; cannot start");
        return 1;
    }
    g_uid = uid;

    /* 2. System trophy module */
    rc = sceSysmoduleLoadModule(ORBIS_SYSMODULE_NP_TROPHY);
    log_hex("LoadModule NP_TROPHY ", (uint32_t)rc);

    /* 2.1 Parse the service label from npbind and register the context.
       Collection games (Uncharted trilogy, Naruto trilogy, etc.) have multiple NPCOMMIDs in
       npbind; labels do not necessarily start at 0, and hard-coding 0 consistently returns
       0x80551626. Registration still retries to handle intermittent 0x805516f4 when the trophy
       service is temporarily unavailable. */
    parse_npbind();
    rc = register_game(0, 1);

    if (rc != 0) {
        char msg[192];
        snprintf(msg, sizeof(msg),
                 "Trophy Unlocker  Trophy registration failed 0x%08x; close and reopen this app",
                 (uint32_t)rc);
        log_str("register gave up\n");
        hold_and_exit(msg);
        return 1;
    }

    /* 3. Count trophies */
    recount_trophies();

    if (g_count <= 0) {
        log_str("No trophy sets in this package\n");
        hold_and_exit("This package has no trophy set (trophy00.trp is invalid)");
        return 1;
    }

    api_refresh();
    load_order();
    boot_frame("Trophy Unlocker  Ready", s_boot_font);

    log_str("entering ui\n");
    ui_run();
    log_str("ui returned\n");

    /* 5. Exit: do not destroy trophy contexts (RegisterContext is asynchronous; let the system
       reclaim them), and **do not return from main**. app_exit() asks the shell to close the app;
       the process then waits resident to avoid libc exit triggering CE-34878-0. */
    log_str("skip destroy (system reclaims)\n");

    app_exit("Trophy Unlocker  Exiting...");

    return 0;                            /* Unreachable; app_exit never returns. */
}
