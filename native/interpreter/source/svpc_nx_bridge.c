#include "svpc_nx_bridge.h"
#include "core.h"
#include <stdint.h>
#include <stddef.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <errno.h>
#include <sys/stat.h>
#include <unistd.h>
#include <malloc.h>
#include <pthread.h>
#include <switch.h>
#include <SDL.h>
#include <curl/curl.h>
#include <mono/metadata/object.h>
#include <mono/metadata/appdomain.h>
#include <mono/utils/mono-publib.h>

extern void svpc_heap_get_sizes(size_t *libnx_out, size_t *mono_out);
extern size_t svpc_jit_get_used_bytes(void);
extern void socket_esnure_init_thread_safe(void);
extern void *__real_dlshim_getSymbol(void *handle, const char *name, char **err, void *user_data);
extern Uint8 __real_SDL_GameControllerGetButton(SDL_GameController *controller, SDL_GameControllerButton button);
extern int __real_SDL_PollEvent(SDL_Event *event);
extern SDL_Window *__real_SDL_CreateWindow(const char *title, int x, int y, int w, int h, Uint32 flags);
extern void __real_SDL_SetWindowSize(SDL_Window *window, int w, int h);

#define SVPC_LIBHANDLE_SDL2 ((intptr_t)0xABC00100)
#define SVPC_MOD_CONFIG_PATH "/switch/SVPC-NX/Mods/SVPC-NX.SwitchHelper/config.json"
#define SVPC_DEFAULT_NRO_PATH "sdmc:/switch/SVPC-NX/SVPC-NX.nro"
#define SVPC_USER_AGENT "SVPC-NX/1.0.0"
#define SVPC_MAX_HTTP_TEXT (1024 * 1024)

static char g_svpc_nro_path[512] = SVPC_DEFAULT_NRO_PATH;
static volatile int g_svpc_force_720p = 0;
static volatile int g_svpc_swap_ab    = 0;
static int g_svpc_cpu_boost           = -1;

static pthread_mutex_t g_net_lock = PTHREAD_MUTEX_INITIALIZER;
static int g_curl_inited = 0;

static volatile int64_t g_dl_now    = 0;
static volatile int64_t g_dl_total  = 0;
static volatile int     g_dl_cancel = 0;

typedef int (*fn_get_cur_mode_t)(int, SDL_DisplayMode *);
typedef int (*fn_get_mode_t)(int, int, SDL_DisplayMode *);
typedef int (*fn_get_bounds_t)(int, SDL_Rect *);

static fn_get_cur_mode_t g_real_get_cur_mode = NULL;
static fn_get_mode_t     g_real_get_mode     = NULL;
static fn_get_bounds_t   g_real_get_bounds   = NULL;

void svpc_nx_bridge_set_nro_path(const char *path)
{
    if (!path || !path[0]) return;
    if (strncmp(path, "sdmc:", 5) == 0) {
        snprintf(g_svpc_nro_path, sizeof(g_svpc_nro_path), "%s", path);
    } else if (path[0] == '/') {
        snprintf(g_svpc_nro_path, sizeof(g_svpc_nro_path), "sdmc:%s", path);
    }
}

static void svpc_load_early_config(void)
{
    FILE *f = fopen(SVPC_MOD_CONFIG_PATH, "rb");
    if (!f) return;
    char buf[2048];
    size_t n = fread(buf, 1, sizeof(buf) - 1, f);
    fclose(f);
    buf[n] = '\0';

    const char *p;
    p = strstr(buf, "\"Force720pDocked\"");
    if (p) {
        const char *c = strchr(p, ':');
        if (c && strstr(c, "true") && (!strchr(c, ',') || strstr(c, "true") < strchr(c, ',')) && (!strchr(c, '}') || strstr(c, "true") < strchr(c, '}')))
            g_svpc_force_720p = 1;
    }
    p = strstr(buf, "\"SwapAB\"");
    if (p) {
        const char *c = strchr(p, ':');
        if (c && strstr(c, "true") && (!strchr(c, ',') || strstr(c, "true") < strchr(c, ',')) && (!strchr(c, '}') || strstr(c, "true") < strchr(c, '}')))
            g_svpc_swap_ab = 1;
    }
}

static int hook_get_cur_mode(int displayIndex, SDL_DisplayMode *mode)
{
    int r = g_real_get_cur_mode ? g_real_get_cur_mode(displayIndex, mode) : SDL_GetCurrentDisplayMode(displayIndex, mode);
    if (r == 0 && mode && g_svpc_force_720p) {
        mode->w = 1280;
        mode->h = 720;
    }
    return r;
}

static int hook_get_mode(int displayIndex, int modeIndex, SDL_DisplayMode *mode)
{
    int r = g_real_get_mode ? g_real_get_mode(displayIndex, modeIndex, mode) : SDL_GetDisplayMode(displayIndex, modeIndex, mode);
    if (r == 0 && mode && g_svpc_force_720p) {
        mode->w = 1280;
        mode->h = 720;
    }
    return r;
}

static int hook_get_bounds(int displayIndex, SDL_Rect *rect)
{
    int r = g_real_get_bounds ? g_real_get_bounds(displayIndex, rect) : SDL_GetDisplayBounds(displayIndex, rect);
    if (r == 0 && rect && g_svpc_force_720p) {
        rect->x = 0;
        rect->y = 0;
        rect->w = 1280;
        rect->h = 720;
    }
    return r;
}

SDL_Window *__wrap_SDL_CreateWindow(const char *title, int x, int y, int w, int h, Uint32 flags)
{
    if (g_svpc_force_720p) {
        w = 1280;
        h = 720;
    }
    return __real_SDL_CreateWindow(title, x, y, w, h, flags);
}

void __wrap_SDL_SetWindowSize(SDL_Window *window, int w, int h)
{
    if (g_svpc_force_720p) {
        int cw = 0, ch = 0;
        SDL_GetWindowSize(window, &cw, &ch);
        if (cw == 1280 && ch == 720) return;
        __real_SDL_SetWindowSize(window, 1280, 720);
        return;
    }
    __real_SDL_SetWindowSize(window, w, h);
}

Uint8 __wrap_SDL_GameControllerGetButton(SDL_GameController *controller, SDL_GameControllerButton button)
{
    if (g_svpc_swap_ab) {
        if (button == SDL_CONTROLLER_BUTTON_A) button = SDL_CONTROLLER_BUTTON_B;
        else if (button == SDL_CONTROLLER_BUTTON_B) button = SDL_CONTROLLER_BUTTON_A;
    }
    return __real_SDL_GameControllerGetButton(controller, button);
}

int __wrap_SDL_PollEvent(SDL_Event *event)
{
    int r = __real_SDL_PollEvent(event);
    if (r && event && g_svpc_swap_ab) {
        if (event->type == SDL_CONTROLLERBUTTONDOWN || event->type == SDL_CONTROLLERBUTTONUP) {
            if (event->cbutton.button == SDL_CONTROLLER_BUTTON_A)
                event->cbutton.button = SDL_CONTROLLER_BUTTON_B;
            else if (event->cbutton.button == SDL_CONTROLLER_BUTTON_B)
                event->cbutton.button = SDL_CONTROLLER_BUTTON_A;
        }
    }
    return r;
}

void *__wrap_dlshim_getSymbol(void *handle, const char *name, char **err, void *user_data)
{
    void *sym = __real_dlshim_getSymbol(handle, name, err, user_data);
    if ((intptr_t)handle == SVPC_LIBHANDLE_SDL2 && name && sym) {
        if (strcmp(name, "SDL_GetCurrentDisplayMode") == 0) {
            g_real_get_cur_mode = (fn_get_cur_mode_t)sym;
            return (void *)hook_get_cur_mode;
        }
        if (strcmp(name, "SDL_GetDisplayMode") == 0) {
            g_real_get_mode = (fn_get_mode_t)sym;
            return (void *)hook_get_mode;
        }
        if (strcmp(name, "SDL_GetDisplayBounds") == 0) {
            g_real_get_bounds = (fn_get_bounds_t)sym;
            return (void *)hook_get_bounds;
        }
    }
    return sym;
}

static void icall_show_error(MonoString *title, MonoString *message)
{
    char *t = title ? mono_string_to_utf8(title) : NULL;
    char *m = message ? mono_string_to_utf8(message) : NULL;
    const char *ts = t ? t : "SVPC-NX Error";
    const char *ms = m ? m : "An error occurred.";

    ErrorApplicationConfig arg;
    memset(&arg, 0, sizeof(arg));
    Result rc = errorApplicationCreate(&arg, ts, ms);
    if (R_SUCCEEDED(rc)) {
        errorApplicationShow(&arg);
    } else {
        fatal_error(ms);
    }

    if (t) mono_free(t);
    if (m) mono_free(m);
}

static MonoString *icall_show_keyboard(MonoString *header, MonoString *initial, int32_t max_len)
{
    char *hdr = header ? mono_string_to_utf8(header) : NULL;
    char *ini = initial ? mono_string_to_utf8(initial) : NULL;

    SwkbdConfig kbd;
    memset(&kbd, 0, sizeof(kbd));
    MonoString *result = NULL;

    if (R_SUCCEEDED(swkbdCreate(&kbd, 0))) {
        swkbdConfigMakePresetDefault(&kbd);
        swkbdConfigSetHeaderText(&kbd, (hdr && hdr[0]) ? hdr : "Enter text");
        if (ini) swkbdConfigSetInitialText(&kbd, ini);
        if (max_len < 1) max_len = 1;
        if (max_len > 500) max_len = 500;
        swkbdConfigSetStringLenMax(&kbd, (u32)max_len);
        swkbdConfigSetOkButtonText(&kbd, "OK");

        char outbuf[512];
        memset(outbuf, 0, sizeof(outbuf));
        if (R_SUCCEEDED(swkbdShow(&kbd, outbuf, sizeof(outbuf)))) {
            result = mono_string_new(mono_domain_get(), outbuf);
        }
        swkbdClose(&kbd);
        SDL_PumpEvents();
        SDL_FlushEvents(SDL_FIRSTEVENT, SDL_LASTEVENT);
    }

    if (hdr) mono_free(hdr);
    if (ini) mono_free(ini);
    return result;
}

static void icall_set_cpu_boost(int32_t enable)
{
    int v = enable ? 1 : 0;
    if (v == g_svpc_cpu_boost) return;
    g_svpc_cpu_boost = v;
    appletSetCpuBoostMode(v ? ApmCpuBoostMode_FastLoad : ApmCpuBoostMode_Normal);
}

static int32_t icall_is_docked(void)
{
    return (appletGetOperationMode() == AppletOperationMode_Console) ? 1 : 0;
}

static void icall_set_force_720p(int32_t enable)
{
    g_svpc_force_720p = enable ? 1 : 0;
}

static void icall_set_swap_ab(int32_t enable)
{
    g_svpc_swap_ab = enable ? 1 : 0;
}

static int64_t icall_get_native_total(void)
{
    size_t libnx_sz = 0, mono_sz = 0;
    svpc_heap_get_sizes(&libnx_sz, &mono_sz);
    return (int64_t)libnx_sz;
}

static int64_t icall_get_native_used(void)
{
    extern size_t svpc_heap_get_used_bytes(void);
    return (int64_t)svpc_heap_get_used_bytes();
}

static int64_t icall_get_native_live(void)
{
    struct mallinfo mi = mallinfo();
    return (int64_t)(uint32_t)mi.uordblks;
}

static int64_t icall_get_native_free(void)
{
    struct mallinfo mi = mallinfo();
    return (int64_t)(uint32_t)mi.fordblks;
}

static int64_t icall_get_mono_total(void)
{
    size_t libnx_sz = 0, mono_sz = 0;
    svpc_heap_get_sizes(&libnx_sz, &mono_sz);
    return (int64_t)mono_sz;
}

static int64_t icall_get_jit_total(void)
{
    return (int64_t)(64 * 1024 * 1024);
}

static int64_t icall_get_jit_used(void)
{
    return (int64_t)svpc_jit_get_used_bytes();
}

static int svpc_has_internet_impl(void)
{
    NifmInternetConnectionType type = 0;
    u32 strength = 0;
    NifmInternetConnectionStatus status = NifmInternetConnectionStatus_ConnectingUnknown1;
    Result rc = nifmInitialize(NifmServiceType_User);
    if (R_FAILED(rc)) return 0;
    rc = nifmGetInternetConnectionStatus(&type, &strength, &status);
    nifmExit();
    return (R_SUCCEEDED(rc) && status == NifmInternetConnectionStatus_Connected) ? 1 : 0;
}

static void svpc_ensure_net_init(void)
{
    pthread_mutex_lock(&g_net_lock);
    if (!g_curl_inited) {
        socket_esnure_init_thread_safe();
        if (curl_global_init(CURL_GLOBAL_DEFAULT) == CURLE_OK) {
            g_curl_inited = 1;
        }
    }
    pthread_mutex_unlock(&g_net_lock);
}

static int32_t icall_has_internet(void)
{
    return svpc_has_internet_impl() ? 1 : 0;
}

typedef struct {
    char *data;
    size_t len;
    size_t cap;
} SvpcMemBuf;

static size_t svpc_curl_write_mem(void *ptr, size_t size, size_t nmemb, void *userdata)
{
    size_t add = size * nmemb;
    SvpcMemBuf *mb = (SvpcMemBuf *)userdata;
    if (add == 0) return 0;
    if (mb->len + add + 1 > SVPC_MAX_HTTP_TEXT) return 0;
    if (mb->len + add + 1 > mb->cap) {
        size_t ncap = mb->cap ? mb->cap * 2 : 16384;
        while (ncap < mb->len + add + 1) ncap *= 2;
        if (ncap > SVPC_MAX_HTTP_TEXT) ncap = SVPC_MAX_HTTP_TEXT;
        char *nb = (char *)realloc(mb->data, ncap);
        if (!nb) return 0;
        mb->data = nb;
        mb->cap = ncap;
    }
    memcpy(mb->data + mb->len, ptr, add);
    mb->len += add;
    mb->data[mb->len] = '\0';
    return add;
}

static MonoString *icall_http_get_text(MonoString *url_str)
{
    if (!url_str || !svpc_has_internet_impl()) return NULL;
    char *url = mono_string_to_utf8(url_str);
    if (!url) return NULL;

    svpc_ensure_net_init();
    MonoString *ret = NULL;
    CURL *curl = curl_easy_init();
    if (curl) {
        SvpcMemBuf mb = { NULL, 0, 0 };
        struct curl_slist *hdrs = NULL;
        hdrs = curl_slist_append(hdrs, "Accept: application/vnd.github+json");

        curl_easy_setopt(curl, CURLOPT_URL, url);
        curl_easy_setopt(curl, CURLOPT_USERAGENT, SVPC_USER_AGENT);
        curl_easy_setopt(curl, CURLOPT_HTTPHEADER, hdrs);
        curl_easy_setopt(curl, CURLOPT_FOLLOWLOCATION, 1L);
        curl_easy_setopt(curl, CURLOPT_MAXREDIRS, 8L);
        curl_easy_setopt(curl, CURLOPT_CONNECTTIMEOUT, 10L);
        curl_easy_setopt(curl, CURLOPT_TIMEOUT, 20L);
        curl_easy_setopt(curl, CURLOPT_NOSIGNAL, 1L);
        curl_easy_setopt(curl, CURLOPT_SSL_VERIFYPEER, 0L);
        curl_easy_setopt(curl, CURLOPT_SSL_VERIFYHOST, 0L);
        curl_easy_setopt(curl, CURLOPT_WRITEFUNCTION, svpc_curl_write_mem);
        curl_easy_setopt(curl, CURLOPT_WRITEDATA, &mb);

        CURLcode res = curl_easy_perform(curl);
        long http_code = 0;
        curl_easy_getinfo(curl, CURLINFO_RESPONSE_CODE, &http_code);
        if (res == CURLE_OK && http_code >= 200 && http_code < 300 && mb.data) {
            ret = mono_string_new(mono_domain_get(), mb.data);
        }

        if (mb.data) free(mb.data);
        if (hdrs) curl_slist_free_all(hdrs);
        curl_easy_cleanup(curl);
    }

    mono_free(url);
    return ret;
}

static size_t svpc_curl_write_file(void *ptr, size_t size, size_t nmemb, void *userdata)
{
    if (g_dl_cancel) return 0;
    return fwrite(ptr, size, nmemb, (FILE *)userdata);
}

static int svpc_curl_xferinfo(void *clientp, curl_off_t dltotal, curl_off_t dlnow, curl_off_t ultotal, curl_off_t ulnow)
{
    (void)clientp; (void)ultotal; (void)ulnow;
    g_dl_now = (int64_t)dlnow;
    if (dltotal > 0) g_dl_total = (int64_t)dltotal;
    return g_dl_cancel ? 1 : 0;
}

static int32_t icall_http_download_file(MonoString *url_str, MonoString *dest_str)
{
    g_dl_now = 0;
    g_dl_total = 0;
    g_dl_cancel = 0;
    if (!url_str || !dest_str || !svpc_has_internet_impl()) return 0;

    char *url = mono_string_to_utf8(url_str);
    char *dest = mono_string_to_utf8(dest_str);
    if (!url || !dest) {
        if (url) mono_free(url);
        if (dest) mono_free(dest);
        return 0;
    }

    svpc_ensure_net_init();
    int32_t status = 0;
    FILE *fp = fopen(dest, "wb");
    if (fp) {
        static char iobuf[65536];
        setvbuf(fp, iobuf, _IOFBF, sizeof(iobuf));

        CURL *curl = curl_easy_init();
        if (curl) {
            curl_easy_setopt(curl, CURLOPT_URL, url);
            curl_easy_setopt(curl, CURLOPT_USERAGENT, SVPC_USER_AGENT);
            curl_easy_setopt(curl, CURLOPT_FOLLOWLOCATION, 1L);
            curl_easy_setopt(curl, CURLOPT_MAXREDIRS, 10L);
            curl_easy_setopt(curl, CURLOPT_CONNECTTIMEOUT, 15L);
            curl_easy_setopt(curl, CURLOPT_LOW_SPEED_LIMIT, 1024L);
            curl_easy_setopt(curl, CURLOPT_LOW_SPEED_TIME, 20L);
            curl_easy_setopt(curl, CURLOPT_NOSIGNAL, 1L);
            curl_easy_setopt(curl, CURLOPT_SSL_VERIFYPEER, 0L);
            curl_easy_setopt(curl, CURLOPT_SSL_VERIFYHOST, 0L);
            curl_easy_setopt(curl, CURLOPT_WRITEFUNCTION, svpc_curl_write_file);
            curl_easy_setopt(curl, CURLOPT_WRITEDATA, fp);
            curl_easy_setopt(curl, CURLOPT_NOPROGRESS, 0L);
            curl_easy_setopt(curl, CURLOPT_XFERINFOFUNCTION, svpc_curl_xferinfo);
            curl_easy_setopt(curl, CURLOPT_XFERINFODATA, NULL);

            CURLcode res = curl_easy_perform(curl);
            long http_code = 0;
            curl_easy_getinfo(curl, CURLINFO_RESPONSE_CODE, &http_code);
            curl_easy_cleanup(curl);

            if (g_dl_cancel) {
                status = -2;
            } else if (res == CURLE_OK && http_code >= 200 && http_code < 300) {
                status = 1;
            }
        }
        fclose(fp);
        if (status != 1) remove(dest);
    }

    mono_free(url);
    mono_free(dest);
    return status;
}

static int64_t icall_get_download_now(void)
{
    return g_dl_now;
}

static int64_t icall_get_download_total(void)
{
    return g_dl_total;
}

static void icall_cancel_download(void)
{
    g_dl_cancel = 1;
}

static void icall_restart_app(void)
{
    g_dl_cancel = 1;
    fflush(NULL);
    svpc_nx_bridge_shutdown();
    if (envHasNextLoad()) {
        const char *nro = g_svpc_nro_path[0] ? g_svpc_nro_path : SVPC_DEFAULT_NRO_PATH;
        envSetNextLoad(nro, nro);
    }
    exit(0);
}

void svpc_nx_bridge_init(void)
{
    svpc_load_early_config();
    mono_add_internal_call("SvpcNxLauncher.NativeBridge::ShowError", (const void *)icall_show_error);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::ShowKeyboard", (const void *)icall_show_keyboard);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::SetCpuBoost", (const void *)icall_set_cpu_boost);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::IsDocked", (const void *)icall_is_docked);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::SetForce720p", (const void *)icall_set_force_720p);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::SetSwapAB", (const void *)icall_set_swap_ab);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::GetNativeTotal", (const void *)icall_get_native_total);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::GetNativeUsed", (const void *)icall_get_native_used);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::GetNativeLive", (const void *)icall_get_native_live);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::GetNativeFree", (const void *)icall_get_native_free);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::GetMonoTotal", (const void *)icall_get_mono_total);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::GetJitTotal", (const void *)icall_get_jit_total);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::GetJitUsed", (const void *)icall_get_jit_used);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::HasInternet", (const void *)icall_has_internet);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::HttpGetText", (const void *)icall_http_get_text);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::HttpDownloadFile", (const void *)icall_http_download_file);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::GetDownloadNow", (const void *)icall_get_download_now);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::GetDownloadTotal", (const void *)icall_get_download_total);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::CancelDownload", (const void *)icall_cancel_download);
    mono_add_internal_call("SvpcSwitchHelper.NativeBridge::RestartApp", (const void *)icall_restart_app);
}

void svpc_nx_bridge_shutdown(void)
{
    g_dl_cancel = 1;
    if (g_svpc_cpu_boost == 1) {
        g_svpc_cpu_boost = 0;
        appletSetCpuBoostMode(ApmCpuBoostMode_Normal);
    }
    if (g_curl_inited) {
        curl_global_cleanup();
        g_curl_inited = 0;
    }
}

extern int __real_rename(const char *oldpath, const char *newpath);

int __wrap_rename(const char *oldpath, const char *newpath)
{
    int rc = __real_rename(oldpath, newpath);
    if (rc != 0 && errno == EEXIST && oldpath && newpath && strcmp(oldpath, newpath) != 0)
    {
        struct stat st;
        if (stat(newpath, &st) == 0 && !S_ISDIR(st.st_mode))
        {
            if (unlink(newpath) == 0)
            {
                rc = __real_rename(oldpath, newpath);
            }
        }
    }
    return rc;
}
