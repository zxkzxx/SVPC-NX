#include <stdio.h>
#include <stdint.h>
#include <stddef.h>
#include <string.h>
#include <errno.h>
#include <reent.h>
#include <unistd.h>
#include <pthread.h>
#include <switch.h>
#include <io_util.h>

#define SVPC_GRANULE_SHIFT   16
#define SVPC_GRANULE_SIZE    ((size_t)1 << SVPC_GRANULE_SHIFT)
#define SVPC_GRANULE_MASK    (SVPC_GRANULE_SIZE - 1)
#define SVPC_MAX_GRANULES    65536
#define SVPC_BITMAP_WORDS    (SVPC_MAX_GRANULES / 64)
#define SVPC_GUARD_GRANULES  64
#define SVPC_GUARD_BYTES     (SVPC_GUARD_GRANULES * SVPC_GRANULE_SIZE)
#define SVPC_HARD_GUARD      (SVPC_GUARD_BYTES / 2)

extern void mono_account_mem(int type, ssize_t size);
extern void *mono_thread_info_current_unchecked(void);

static pthread_mutex_t    g_mono_lock = PTHREAD_MUTEX_INITIALIZER;
static uintptr_t          g_pool_start = 0;
static uintptr_t          g_pool_end = 0;
static size_t             g_total_granules = 0;
static volatile uintptr_t g_native_brk = 0;
static volatile size_t    g_mono_lowest_granule = 0;
static volatile size_t    g_mono_live_granules = 0;
static uint64_t           g_mono_bitmap[SVPC_BITMAP_WORDS];

static inline int bitmap_test(size_t idx)
{
    return (int)((g_mono_bitmap[idx >> 6] >> (idx & 63)) & 1ULL);
}

static inline void bitmap_set_range(size_t start, size_t count)
{
    for (size_t i = start; i < start + count; i++)
        g_mono_bitmap[i >> 6] |= (1ULL << (i & 63));
}

static inline void bitmap_clear_range(size_t start, size_t count)
{
    for (size_t i = start; i < start + count; i++)
        g_mono_bitmap[i >> 6] &= ~(1ULL << (i & 63));
}

static inline int *mono_crit_flag_ptr(void)
{
    void *ti = mono_thread_info_current_unchecked();
    return ti ? (int *)((char *)ti + 1808) : NULL;
}

static void *mono_alloc_top_down_locked(size_t length, size_t align_bytes)
{
    if (length == 0 || g_total_granules == 0)
        return NULL;

    size_t need = (length + SVPC_GRANULE_MASK) >> SVPC_GRANULE_SHIFT;
    if (need == 0 || need > g_total_granules)
        return NULL;

    uintptr_t nat_brk = __atomic_load_n(&g_native_brk, __ATOMIC_ACQUIRE);
    uintptr_t native_top = (nat_brk + SVPC_GRANULE_MASK) & ~(uintptr_t)SVPC_GRANULE_MASK;
    size_t native_granules = (native_top > g_pool_start)
        ? (size_t)((native_top - g_pool_start) >> SVPC_GRANULE_SHIFT)
        : 0;
    size_t min_granule = native_granules + SVPC_GUARD_GRANULES;
    if (min_granule + need > g_total_granules)
        return NULL;

    uintptr_t align_mask = align_bytes - 1;
    size_t run = 0;
    size_t i = g_total_granules;

    while (i > min_granule) {
        size_t idx = i - 1;
        if (run == 0 && (idx & 63) == 63 && idx >= min_granule + 63 && g_mono_bitmap[idx >> 6] == ~0ULL) {
            i -= 64;
            continue;
        }
        if (bitmap_test(idx)) {
            run = 0;
        } else {
            run++;
            if (run >= need) {
                uintptr_t cand = g_pool_start + (idx << SVPC_GRANULE_SHIFT);
                if ((cand & align_mask) == 0) {
                    size_t prev_low = __atomic_load_n(&g_mono_lowest_granule, __ATOMIC_RELAXED);
                    if (idx < prev_low) {
                        __atomic_store_n(&g_mono_lowest_granule, idx, __ATOMIC_RELEASE);
                        __atomic_thread_fence(__ATOMIC_SEQ_CST);
                        uintptr_t nat_chk = __atomic_load_n(&g_native_brk, __ATOMIC_ACQUIRE);
                        if (cand < nat_chk + SVPC_HARD_GUARD) {
                            __atomic_store_n(&g_mono_lowest_granule, prev_low, __ATOMIC_RELEASE);
                            return NULL;
                        }
                    }
                    bitmap_set_range(idx, need);
                    __atomic_store_n(&g_mono_live_granules,
                        __atomic_load_n(&g_mono_live_granules, __ATOMIC_RELAXED) + need,
                        __ATOMIC_RELAXED);
                    return (void *)cand;
                }
            }
        }
        i--;
    }

    return NULL;
}

void heap_debug(void)
{
    uintptr_t nat_brk = __atomic_load_n(&g_native_brk, __ATOMIC_RELAXED);
    size_t mono_live  = __atomic_load_n(&g_mono_live_granules, __ATOMIC_RELAXED);
    size_t total_mb   = (g_pool_end > g_pool_start) ? (size_t)(g_pool_end - g_pool_start) / (1024 * 1024) : 0;
    size_t native_mb  = (nat_brk > g_pool_start) ? (size_t)(nat_brk - g_pool_start) / (1024 * 1024) : 0;
    size_t mono_mb    = (mono_live * SVPC_GRANULE_SIZE) / (1024 * 1024);

    io_debugf("Shared heap: %p-%p (%zu MB total | native %zu MB | mono %zu MB)",
        (void *)g_pool_start, (void *)g_pool_end, total_mb, native_mb, mono_mb);
}

void __wrap_mono_nx_fakemmap_init(intptr_t memory_start, intptr_t memory_end)
{
    (void)memory_start;
    (void)memory_end;
}

void __wrap_mono_nx_fakemmap_release(void)
{
}

void *__wrap_mono_valloc(void *addr, size_t length, int flags, int type)
{
    if ((flags & 0x80) && addr != NULL)
        return NULL;

    pthread_mutex_lock(&g_mono_lock);
    int *crit = mono_crit_flag_ptr();
    if (crit) *crit = 1;
    void *ptr = mono_alloc_top_down_locked(length, SVPC_GRANULE_SIZE);
    if (crit) *crit = 0;
    pthread_mutex_unlock(&g_mono_lock);

    if (ptr) {
        memset(ptr, 0, length);
        mono_account_mem(type, (ssize_t)length);
    }
    return ptr;
}

void *__wrap_mono_valloc_aligned(size_t length, size_t alignment, int flags, int type)
{
    (void)flags;
    if (alignment == 0 || (alignment & (alignment - 1)) != 0)
        return NULL;

    size_t align_bytes = (alignment < SVPC_GRANULE_SIZE) ? SVPC_GRANULE_SIZE : alignment;
    if ((align_bytes & SVPC_GRANULE_MASK) != 0)
        return NULL;

    pthread_mutex_lock(&g_mono_lock);
    int *crit = mono_crit_flag_ptr();
    if (crit) *crit = 1;
    void *ptr = mono_alloc_top_down_locked(length, align_bytes);
    if (crit) *crit = 0;
    pthread_mutex_unlock(&g_mono_lock);

    if (ptr) {
        memset(ptr, 0, length);
        mono_account_mem(type, (ssize_t)length);
    }
    return ptr;
}

int __wrap_mono_vfree(void *addr, size_t length, int type)
{
    if (!addr || length == 0)
        return 0;

    uintptr_t uaddr = (uintptr_t)addr;
    if (uaddr < g_pool_start || uaddr >= g_pool_end)
        return 0;

    size_t start_idx = (uaddr - g_pool_start) >> SVPC_GRANULE_SHIFT;
    size_t count = (length + SVPC_GRANULE_MASK) >> SVPC_GRANULE_SHIFT;
    if (start_idx + count > g_total_granules)
        count = g_total_granules - start_idx;

    pthread_mutex_lock(&g_mono_lock);
    int *crit = mono_crit_flag_ptr();
    if (crit) *crit = 1;

    bitmap_clear_range(start_idx, count);
    size_t live = __atomic_load_n(&g_mono_live_granules, __ATOMIC_RELAXED);
    __atomic_store_n(&g_mono_live_granules, (live >= count) ? (live - count) : 0, __ATOMIC_RELAXED);

    size_t cur_low = __atomic_load_n(&g_mono_lowest_granule, __ATOMIC_RELAXED);
    if (start_idx <= cur_low) {
        size_t scan = cur_low;
        while (scan < g_total_granules) {
            if ((scan & 63) == 0 && g_mono_bitmap[scan >> 6] == 0ULL) {
                scan += 64;
                continue;
            }
            if (bitmap_test(scan))
                break;
            scan++;
        }
        __atomic_store_n(&g_mono_lowest_granule,
            (scan < g_total_granules) ? scan : g_total_granules,
            __ATOMIC_RELEASE);
    }

    if (crit) *crit = 0;
    pthread_mutex_unlock(&g_mono_lock);

    mono_account_mem(type, -(ssize_t)length);
    return 0;
}

void *__wrap__sbrk_r(struct _reent *reent, ptrdiff_t incr)
{
    uintptr_t cur = __atomic_load_n(&g_native_brk, __ATOMIC_RELAXED);
    extern char *fake_heap_start;
    uintptr_t fhs = ((uintptr_t)fake_heap_start + 15u) & ~(uintptr_t)15u;
    if (cur < fhs) {
        cur = fhs;
        __atomic_store_n(&g_native_brk, cur, __ATOMIC_RELEASE);
    }
    if (incr == 0)
        return (void *)cur;

    if (incr > 0) {
        size_t inc = (size_t)incr;
        size_t mono_g = __atomic_load_n(&g_mono_lowest_granule, __ATOMIC_ACQUIRE);
        uintptr_t mono_low = g_pool_start + (mono_g << SVPC_GRANULE_SHIFT);
        uintptr_t limit = (mono_low > g_pool_start + SVPC_GUARD_BYTES) ? (mono_low - SVPC_GUARD_BYTES) : g_pool_start;

        if (cur > limit || inc > (size_t)(limit - cur)) {
            if (reent) reent->_errno = ENOMEM;
            return (void *)-1;
        }

        uintptr_t next = cur + inc;
        __atomic_store_n(&g_native_brk, next, __ATOMIC_RELEASE);
        __atomic_thread_fence(__ATOMIC_SEQ_CST);

        size_t mono_g2 = __atomic_load_n(&g_mono_lowest_granule, __ATOMIC_ACQUIRE);
        uintptr_t mono_low2 = g_pool_start + (mono_g2 << SVPC_GRANULE_SHIFT);
        if (mono_low2 < g_pool_start + SVPC_HARD_GUARD || next > mono_low2 - SVPC_HARD_GUARD) {
            __atomic_store_n(&g_native_brk, cur, __ATOMIC_RELEASE);
            if (reent) reent->_errno = ENOMEM;
            return (void *)-1;
        }
        return (void *)cur;
    } else {
        size_t dec = (size_t)(-incr);
        if (dec > (size_t)(cur - g_pool_start)) {
            if (reent) reent->_errno = ENOMEM;
            return (void *)-1;
        }
        __atomic_store_n(&g_native_brk, cur - dec, __ATOMIC_RELEASE);
        return (void *)cur;
    }
}

void __libnx_initheap(void)
{
    void *addr = NULL;
    size_t size = 0;
    size_t mem_available = 0, mem_used = 0;
    extern size_t __nx_heap_size;

    if (envHasHeapOverride()) {
        addr = envGetHeapOverrideAddr();
        size = envGetHeapOverrideSize();
    } else {
        if (__nx_heap_size == 0) {
            svcGetInfo(&mem_available, InfoType_TotalMemorySize, CUR_PROCESS_HANDLE, 0);
            svcGetInfo(&mem_used, InfoType_UsedMemorySize, CUR_PROCESS_HANDLE, 0);
            if (mem_available > mem_used + 0x200000)
                size = (mem_available - mem_used - 0x200000) & ~0x1FFFFF;
            if (size == 0)
                size = 0x2000000 * 16;
        } else {
            size = __nx_heap_size;
        }

        Result rc = svcSetHeapSize(&addr, size);
        if (R_FAILED(rc))
            diagAbortWithResult(MAKERESULT(Module_Libnx, LibnxError_HeapAllocFailed));
    }

    uintptr_t start = ((uintptr_t)addr + SVPC_GRANULE_MASK) & ~(uintptr_t)SVPC_GRANULE_MASK;
    uintptr_t end   = ((uintptr_t)addr + size) & ~(uintptr_t)SVPC_GRANULE_MASK;
    size_t granules = (end > start) ? (size_t)((end - start) >> SVPC_GRANULE_SHIFT) : 0;
    if (granules > SVPC_MAX_GRANULES) {
        granules = SVPC_MAX_GRANULES;
        end = start + (granules << SVPC_GRANULE_SHIFT);
    }

    g_pool_start = start;
    g_pool_end = end;
    g_total_granules = granules;
    __atomic_store_n(&g_native_brk, start, __ATOMIC_RELAXED);
    __atomic_store_n(&g_mono_lowest_granule, granules, __ATOMIC_RELAXED);
    __atomic_store_n(&g_mono_live_granules, 0, __ATOMIC_RELAXED);
    memset(g_mono_bitmap, 0, sizeof(g_mono_bitmap));

    extern char *fake_heap_start;
    extern char *fake_heap_end;
    fake_heap_start = (char *)g_pool_start;
    fake_heap_end   = (char *)g_pool_end;
}

void svpc_heap_get_sizes(size_t *libnx_out, size_t *mono_out)
{
    size_t mono_g     = __atomic_load_n(&g_mono_lowest_granule, __ATOMIC_RELAXED);
    uintptr_t nat_brk = __atomic_load_n(&g_native_brk, __ATOMIC_RELAXED);
    uintptr_t mono_low = g_pool_start + (mono_g << SVPC_GRANULE_SHIFT);

    size_t nat_cap  = (mono_low > g_pool_start + SVPC_GUARD_BYTES) ? (size_t)(mono_low - g_pool_start - SVPC_GUARD_BYTES) : 0;
    size_t mono_cap = (g_pool_end > nat_brk + SVPC_GUARD_BYTES) ? (size_t)(g_pool_end - nat_brk - SVPC_GUARD_BYTES) : 0;

    if (libnx_out) *libnx_out = nat_cap;
    if (mono_out)  *mono_out  = mono_cap;
}

size_t svpc_heap_get_used_bytes(void)
{
    uintptr_t nat_brk = __atomic_load_n(&g_native_brk, __ATOMIC_RELAXED);
    return (nat_brk > g_pool_start) ? (size_t)(nat_brk - g_pool_start) : 0;
}