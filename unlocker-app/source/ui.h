#ifndef UI_H
#define UI_H

#include <stdint.h>

/* Provided by main.c */
int api_count(void);
int api_get(int id, char *name, int cap, int *unlocked);
int api_get_desc(int id, char *desc, int cap);   /* Trophy description (TrophyDetails) */
int api_get_grade(int id);                       /* 1 Platinum, 2 Gold, 3 Silver, 4 Bronze, 0 unknown */
int api_unlock(int id);
void api_refresh(void);
int api_order_len(void);
int api_order_get(int i, int *id, int *delay_sec);
int api_user_id(void);

/* Multiple trophy sets (collection games): one option per NPCOMMID in npbind. */
int api_game_count(void);
int api_game_cur(void);
int api_game_info(int idx, char *commid, int cap, uint32_t *label);
int api_switch_game(int idx);       /* Registers the context again and recounts trophies; 0 = success */

/* Enters the main UI loop and returns when the user exits. */
void ui_run(void);

#endif
