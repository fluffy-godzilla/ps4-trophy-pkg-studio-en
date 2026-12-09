#include "plugin_common.h"

#include <string.h>
#include <stdio.h>
#include <stdarg.h>

/* Plugin logging writes directly to a file — no dependence on klog or TCP capture.
 * Prefer /data/GoldHEN/ and fall back to /data/ if it is unwritable. */
void plog(const char *fmt, ...)
{
    static const char *paths[] = {
        "/data/GoldHEN/trophy_unlocker.log",
        "/data/trophy_unlocker.log",
    };

    FILE *f = NULL;
    for (int i = 0; i < 2 && !f; i++)
        f = fopen(paths[i], "a");
    if (!f)
        return;

    va_list ap;
    va_start(ap, fmt);
    vfprintf(f, fmt, ap);
    va_end(ap);

    fflush(f);
    fclose(f);
}

/* Approach based on OSM-Made/PS4-Notify. */
void NotifyStatic(const char *IconUri, const char *text)
{
    OrbisNotificationRequest Buffer;
    memset(&Buffer, 0, sizeof(Buffer));

    Buffer.type = NotificationRequest;
    Buffer.unk3 = 0;
    Buffer.useIconImageUri = 1;
    Buffer.targetId = -1;
    strncpy(Buffer.message, text, sizeof(Buffer.message) - 1);
    strncpy(Buffer.iconUri, IconUri, sizeof(Buffer.iconUri) - 1);

    sceKernelSendNotificationRequest(0, &Buffer, sizeof(Buffer), 0);
}

void Notify(const char *IconUri, const char *FMT, ...)
{
    OrbisNotificationRequest Buffer;
    memset(&Buffer, 0, sizeof(Buffer));

    va_list args;
    va_start(args, FMT);
    vsnprintf(Buffer.message, sizeof(Buffer.message), FMT, args);
    va_end(args);

    Buffer.type = NotificationRequest;
    Buffer.unk3 = 0;
    Buffer.useIconImageUri = 1;
    Buffer.targetId = -1;
    strncpy(Buffer.iconUri, IconUri, sizeof(Buffer.iconUri) - 1);

    sceKernelSendNotificationRequest(0, &Buffer, sizeof(Buffer), 0);
}
