#include <stdint.h>
#include <stddef.h>
#include <stdio.h>
#include <switch.h>

extern void *__real_nx_jit_new(size_t size);
extern void *nx_jit_rw_to_rx(const void *address);
extern uint8_t *__real_mono_codeman_enable_write_ex(void *address, const char *trace_line);
extern uint8_t *__real_mono_codeman_disable_write_ex(void *address, const char *trace_line);
extern void __real_mono_arch_flush_icache(uint8_t *code, int size);

static volatile uintptr_t g_fast_rw_base = 0;
static volatile uintptr_t g_fast_rx_base = 0;
static const size_t       g_fast_pool_size = 64 * 1024 * 1024;
static volatile size_t    g_fast_jit_used  = 0;

size_t svpc_jit_get_used_bytes(void) { return g_fast_jit_used; }

void *__wrap_nx_jit_new(size_t size) {
    void *node = __real_nx_jit_new(size);
    if (node) {
        size_t aligned = (size + 0xFFF) & ~(size_t)0xFFF;
        if (aligned == 0) aligned = 0x1000;
        size_t next = __atomic_add_fetch(&g_fast_jit_used, aligned, __ATOMIC_RELAXED);
        if (next > g_fast_pool_size) g_fast_jit_used = g_fast_pool_size;
    }
    if (node && g_fast_rw_base == 0) {
        /* Try offset 8 (next, nativeJit) and offset 0, verified against nx_jit_rw_to_rx */
        size_t offsets[2] = { sizeof(void *), 0 };
        for (int i = 0; i < 2; i++) {
            Jit *j = (Jit *)((uint8_t *)node + offsets[i]);
            if (j->rw_addr && j->rx_addr && j->rw_addr != j->rx_addr &&
                nx_jit_rw_to_rx(j->rw_addr) == j->rx_addr) {
                g_fast_rx_base = (uintptr_t)j->rx_addr;
                __sync_synchronize();
                g_fast_rw_base = (uintptr_t)j->rw_addr;
                FILE *f = NULL;
                if (f) {
                    fprintf(f, "[FAST-JIT] VERIFIED pool rw=%p rx=%p off=%zu size=0x%zx\n",
                        j->rw_addr, j->rx_addr, offsets[i], g_fast_pool_size);
                    fclose(f);
                }
                break;
            }
        }
    }
    return node;
}

static inline int fast_in_rw(uintptr_t a, uintptr_t rw) {
    return (a >= rw && a < rw + g_fast_pool_size);
}

static inline int fast_in_rx(uintptr_t a, uintptr_t rx) {
    return (a >= rx && a < rx + g_fast_pool_size);
}

uint8_t *__wrap_mono_codeman_enable_write_ex(void *address, const char *trace_line) {
    uintptr_t rw = g_fast_rw_base;
    if (rw && address) {
        uintptr_t rx = g_fast_rx_base;
        uintptr_t a = (uintptr_t)address;
        if (fast_in_rx(a, rx))
            return (uint8_t *)(rw + (a - rx));
        if (fast_in_rw(a, rw))
            return (uint8_t *)a;
    }
    return __real_mono_codeman_enable_write_ex(address, trace_line);
}

uint8_t *__wrap_mono_codeman_disable_write_ex(void *address, const char *trace_line) {
    uintptr_t rw = g_fast_rw_base;
    if (rw && address) {
        uintptr_t rx = g_fast_rx_base;
        uintptr_t a = (uintptr_t)address;
        uintptr_t off = 0;
        int matched = 0;
        if (fast_in_rw(a, rw)) {
            off = a - rw;
            matched = 1;
        } else if (fast_in_rx(a, rx)) {
            off = a - rx;
            matched = 1;
        }
        if (matched) {
            uintptr_t start_off = (off >= 64) ? ((off - 64) & ~(uintptr_t)63) : 0;
            size_t flush_len = 8192;
            if (start_off + flush_len > g_fast_pool_size)
                flush_len = g_fast_pool_size - start_off;
            armDCacheFlush((void *)(rw + start_off), flush_len);
            armICacheInvalidate((void *)(rx + start_off), flush_len);
            return (uint8_t *)(rx + off);
        }
    }
    return __real_mono_codeman_disable_write_ex(address, trace_line);
}

void __wrap_mono_arch_flush_icache(uint8_t *code, int size) {
    if (!code || size <= 0)
        return;
    uintptr_t rw = g_fast_rw_base;
    if (rw) {
        uintptr_t rx = g_fast_rx_base;
        uintptr_t a = (uintptr_t)code;
        size_t len = (size_t)size;
        if (fast_in_rw(a, rw)) {
            uintptr_t off = a - rw;
            if (off + len > g_fast_pool_size) len = g_fast_pool_size - off;
            armDCacheFlush((void *)(rw + off), len);
            armICacheInvalidate((void *)(rx + off), len);
            return;
        }
        if (fast_in_rx(a, rx)) {
            uintptr_t off = a - rx;
            if (off + len > g_fast_pool_size) len = g_fast_pool_size - off;
            armDCacheFlush((void *)(rw + off), len);
            armICacheInvalidate((void *)(rx + off), len);
            return;
        }
    }
    armDCacheFlush(code, (size_t)size);
    armICacheInvalidate(code, (size_t)size);
}