/*
 * plugin_common.h - GoldHEN plugin shared definitions
 *
 * The upstream file of the same name also depends on git_ver.h (generated during build).
 * This version omits that portion and keeps only the macros and Notify required by the plugin,
 * making standalone builds easier.
 */
#ifndef _PLUGIN_COMMON_H_
#define _PLUGIN_COMMON_H_

#include <stdint.h>
#include <stdarg.h>
#include <stddef.h>

#include <Common.h>          /* GoldHEN SDK：klog / OrbisNotificationRequest */

/* Fixed-width aliases from the official plugin_common.h; the plugin template uses s32/s64
 * in module_start/module_stop signatures, and compilation fails without them. */
#define u8  uint8_t
#define u16 uint16_t
#define u32 uint32_t
#define u64 uint64_t
#define s8  int8_t
#define s16 int16_t
#define s32 int32_t
#define s64 int64_t
#define f32 float
#define f64 double

#define GOLDHEN_PATH      "/data/GoldHEN"
#define TEX_ICON_SYSTEM   "cxml://psnotification/tex_icon_system"

#define attr_module_hidden __attribute__((weak)) __attribute__((visibility("hidden")))
#define attr_public        __attribute__((visibility("default")))

/* Always log to a file: -D__USE_PRINTF__ can replace klog with printf, which is not visible,
 * and plugins have no printf output destination. File logging is most reliable. */
void plog(const char *fmt, ...);

#define debug_printf(a, args...) plog("[trophy] " a, ##args)
#define final_printf(a, args...) plog("(%s:%d) " a, __FILE__, __LINE__, ##args)

void NotifyStatic(const char *IconUri, const char *text);
void Notify(const char *IconUri, const char *FMT, ...);

#endif
