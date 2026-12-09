#ifndef _UNLOCK_ORDER_H_
#define _UNLOCK_ORDER_H_

#define UO_MAX 512

/* Order file: /data/GoldHEN/trophy_unlocker/<TITLEID>.csv
 * One entry per line: trophy ID,delay in milliseconds (how long to wait after unlocking this before the next)
 * Lines beginning with # are comments.
 */

/* Reads the order file into ids/delays and returns the entry count; returns 0 if missing or empty. */
int uo_load(const char *tid, int *ids, int *delays, int max);

/* Generates a template in 1..count-1 order, with trophy 0 (Platinum) last.
 * Returns 0=created, 1=file already exists (not overwritten), -1=failure. */
int uo_write_template(const char *tid, int count, int default_delay_ms);

/* Reads TITLE_ID from /app0/sce_sys/param.sfo; returns 0 on success. */
int uo_title_id(char *out, int len);

#endif
