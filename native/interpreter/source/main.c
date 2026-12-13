#include <stdlib.h>
#include "core.h"
#include <stdio.h>
#include <string.h>

#define STATIC_MONO_SYM(x) do { extern void* x; mono_aot_register_module(x); } while(0)

static void svpc_probe(const char *msg, bool reset)
{
    FILE *f = fopen("sdmc:/mono/aot_probe.txt", reset ? "w" : "a");
    if (f) { fprintf(f, "%s\n", msg); fflush(f); fclose(f); }
}

static void svpc_mono_log(const char *log_domain, const char *log_level, const char *message, mono_bool fatal, void *user_data)
{
    if (fatal || (log_level && (strcmp(log_level, "error") == 0 || strcmp(log_level, "critical") == 0 || strcmp(log_level, "warning") == 0)))
    {
        FILE *f = fopen("sdmc:/mono/aot_probe.txt", "a");
        if (f) {
            fprintf(f, "[MONO-%s] %s: %s (fatal=%d)\n", log_level ? log_level : "?", log_domain ? log_domain : "", message ? message : "", (int)fatal);
            fflush(f);
            fclose(f);
        }
    }
    if (fatal) fatal_error(message);
}

/* SVPC-NX: Fix mono-nx bug in MONO_AOT_MODE_INTERP where mono_aot_only=1 allocates
 * switch jump tables on regular RW heap (mono_mem_manager_alloc) yet mini-runtime.c:1528
 * still calls mono_codeman_enable/disable_write_ex unconditionally. */
extern void* __real_mono_codeman_enable_write_ex(void* rx, const char* tag);
extern void* __real_mono_codeman_disable_write_ex(void* rw, const char* tag);
extern void* nx_jit_find_area(void* addr, int is_write, size_t* out_offset);

void* __wrap_mono_codeman_enable_write_ex(void* rx, const char* tag) {
    if (!rx) return NULL;
    size_t off = 0;
    if (!nx_jit_find_area(rx, 0, &off)) return rx;
    return __real_mono_codeman_enable_write_ex(rx, tag);
}

void* __wrap_mono_codeman_disable_write_ex(void* rw, const char* tag) {
    if (!rw) return NULL;
    size_t off = 0;
    if (!nx_jit_find_area(rw, 1, &off)) return rw;
    return __real_mono_codeman_disable_write_ex(rw, tag);
}
int main(int argc, char *argv[])
{
    svpc_probe("[P1] SVPC-8DLL-XMLPREGEN main() entered", true);

    if (!application_initialize(CONFIG_INI_PATH))
    {
        svpc_probe("[P1-FAIL] application_initialize returned false", false);
        return 1;
    }
    svpc_probe("[P2] application_initialize OK", false);

    MonoDomain *domain = NULL;

    svpc_probe("[P3] registering AOT modules...", false);
    #include "svpc_aot_symbols.h"
    svpc_probe("[P4] AOT modules registered", false);

    mono_jit_set_aot_mode(MONO_AOT_MODE_INTERP);
    application_configure_mono();
    mono_trace_set_log_handler(svpc_mono_log, NULL);
    mono_trace_set_level_string("warning");

        /* SVPC-NX: Tune SGen GC (32MB nursery + concurrent major GC to cut framedrops) */
    setenv("MONO_GC_PARAMS", "major=marksweep-conc", 1);
    extern void mono_gc_params_set(const char *options);
    mono_gc_params_set("major=marksweep-conc");

    svpc_probe("[P5] calling mono_jit_init...", false);
    /* SVPC-NX: Avoid recursive SR/ResourceManager crash in exception.c:137 (mono-nx AOT gotcha) */
    extern int monovm_initialize(int propertyCount, const char **propertyKeys, const char **propertyValues);
    const char *svpc_prop_keys[] = { "System.Resources.UseSystemResourceKeys" };
    const char *svpc_prop_vals[] = { "true" };
    monovm_initialize(1, svpc_prop_keys, svpc_prop_vals);

    domain = mono_jit_init("embedded_mono");
    if (!domain)
    {
        svpc_probe("[P5-FAIL] mono_jit_init returned NULL", false);
        fatal_error("Failed to initialize mono domain\n");
        return 1;
    }
    svpc_probe("[P6] mono_jit_init OK", false);

    char *launch_dll = io_strdup(argc > 1 ? argv[1] : g_config.default_assembly);
    if (!launch_dll)
    {
        fatal_error("No .dll was specified");
        return 1;
    }

    io_debugf("Loading assembly %s", launch_dll);
    application_chdir_to_assembly(launch_dll);

    MonoAssembly *assembly = mono_domain_assembly_open(domain, launch_dll);
    if (!assembly)
    {
        svpc_probe("[P6-FAIL] mono_domain_assembly_open failed", false);
        fatal_error("Failed to load assembly");
        return 1;
    }

    char *monoargs[] = {launch_dll};
    svpc_probe("[P7] calling mono_jit_exec...", false);
    mono_jit_exec(domain, assembly, 1, monoargs);
    svpc_probe("[P8] mono_jit_exec returned", false);

    mono_jit_cleanup(domain);
    free(launch_dll);
    application_terminate();
    return 0;
}


