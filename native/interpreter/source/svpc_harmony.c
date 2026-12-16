#include "svpc_harmony.h"
#include <stdint.h>
#include <stddef.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <pthread.h>
#include <mono/jit/jit.h>
#include <mono/metadata/object.h>
#include <mono/metadata/class.h>

#define MAX_DETOURS 4096
typedef struct {
    MonoMethod *orig;
    MonoMethod *repl;
    uint32_t aot_hits;
    uint32_t jit_hits;
    uint32_t interp_hits;
} SvpcDetourEntry;

static SvpcDetourEntry g_detours[MAX_DETOURS];
static volatile int g_detour_count = 0;
static pthread_mutex_t g_detour_lock = PTHREAD_MUTEX_INITIALIZER;

extern void *__real_mono_aot_get_method(MonoMethod *m, void *err);
extern void *__real_mono_jit_compile_method_inner(MonoMethod *m, int opt, void *err);
extern void *__real_mono_interp_get_imethod(MonoMethod *m);


static void hlog(const char *msg, bool reset) {
    FILE *f = NULL; (void)reset;
    if (f) { fprintf(f, "%s\n", msg); fflush(f); fclose(f); }
}

static SvpcDetourEntry *find_detour(MonoMethod *m) {
    int n = g_detour_count;
    for (int i = 0; i < n; i++) {
        if (g_detours[i].orig == m) return &g_detours[i];
    }
    return NULL;
}

static int svpc_harmony_detour(MonoMethod *orig, MonoMethod *repl) {
    if (!orig || !repl) return -1;
    int idx = -1;
    pthread_mutex_lock(&g_detour_lock);
    for (int i = 0; i < g_detour_count; i++) {
        if (g_detours[i].orig == orig) { idx = i; break; }
    }
    if (idx < 0 && g_detour_count < MAX_DETOURS) {
        idx = g_detour_count++;
        memset(&g_detours[idx], 0, sizeof(SvpcDetourEntry));
        g_detours[idx].orig = orig;
    }
    if (idx >= 0) {
        g_detours[idx].repl = repl;
    }
    pthread_mutex_unlock(&g_detour_lock);
    return 0;
}

void *__wrap_mono_aot_get_method(MonoMethod *m, void *err) {
    if (g_detour_count > 0 && m) {
        SvpcDetourEntry *e = find_detour(m);
        if (e && e->repl) {
            e->aot_hits++;
            if (err) *(uint32_t *)err = 0;
            return NULL;
        }
    }
    return __real_mono_aot_get_method(m, err);
}

void *__wrap_mono_jit_compile_method_inner(MonoMethod *m, int opt, void *err) {
    if (g_detour_count > 0 && m) {
        SvpcDetourEntry *e = find_detour(m);
        if (e && e->repl) {
            e->jit_hits++;
            void *res = __real_mono_jit_compile_method_inner(e->repl, opt, err);
            if (res) {
                return res;
            }
            /* Replacement dynamic method failed to JIT (e.g. invalid transpiler IL):
             * drop the broken detour, clear MonoError, and compile the original method. */
            e->repl = NULL;
            if (err) {
                mono_error_cleanup((MonoError *)err);
            }
            const char *nm = mono_method_get_name(m);
            char buf[256];
            snprintf(buf, sizeof(buf), "[FALLBACK-JIT] %s repl failed -> orig", nm ? nm : "?");
            hlog(buf, false);
            return __real_mono_jit_compile_method_inner(m, opt, err);
        }
    }
    return __real_mono_jit_compile_method_inner(m, opt, err);
}

void *__wrap_mono_interp_get_imethod(MonoMethod *m) {
    if (g_detour_count > 0 && m) {
        SvpcDetourEntry *e = find_detour(m);
        if (e && e->repl) {
            e->interp_hits++;
            m = e->repl;
        }
    }
    return __real_mono_interp_get_imethod(m);
}

void svpc_harmony_init(void) {
    hlog("[HARMONY-JIT] svpc_harmony_init OK (safe fallback enabled)", true);
    mono_add_internal_call("HarmonyLib.Memory::SvpcHarmonyDetour",
                           (const void *)svpc_harmony_detour);
}