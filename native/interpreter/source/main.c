#include <stdlib.h>
#include "core.h"
#include <stdio.h>
#include <string.h>
#include "svpc_harmony.h"
#include "svpc_nx_bridge.h"

    /* HYBRID BCL AOT EXTERNS */
extern void *mono_aot_module_System_Collections_info;
extern void *mono_aot_module_System_Collections_Concurrent_info;
extern void *mono_aot_module_System_Collections_Immutable_info;
extern void *mono_aot_module_System_Linq_info;
extern void *mono_aot_module_System_Private_CoreLib_info;
extern void *mono_aot_module_System_Private_Xml_info;
extern void *mono_aot_module_System_Text_Json_info;
extern void *mono_aot_module_System_Text_RegularExpressions_info;
/* END HYBRID BCL AOT EXTERNS */

static void svpc_probe(const char *msg, bool reset)
{
    FILE *f = NULL; (void)msg; (void)reset;
    if (f) { fprintf(f, "%s\n", msg); fflush(f); fclose(f); }
}

static void svpc_mono_log(const char *log_domain, const char *log_level, const char *message, mono_bool fatal, void *user_data)
{
    if (fatal || (log_level && (strcmp(log_level, "error") == 0 || strcmp(log_level, "critical") == 0 || strcmp(log_level, "warning") == 0)))
    {
        FILE *f = NULL;
        if (f) {
            fprintf(f, "[MONO-%s] %s: %s (fatal=%d)\n", log_level ? log_level : "?", log_domain ? log_domain : "", message ? message : "", (int)fatal);
            fflush(f);
            fclose(f);
        }
    }
    if (fatal) fatal_error(message);
}


int main(int argc, char *argv[])
{
    svpc_probe("[P1] SVPC-JIT-P1-0AOT main() entered", true);

    if (!application_initialize(CONFIG_INI_PATH))
    {
        svpc_probe("[P1-FAIL] application_initialize returned false", false);
        return 1;
    }
    svpc_probe("[P2] application_initialize OK", false);

    MonoDomain *domain = NULL;

    svpc_probe("[P3] registering AOT modules...", false);
    /* HYBRID BCL AOT REGISTER */
    mono_aot_register_module(mono_aot_module_System_Collections_info);
    mono_aot_register_module(mono_aot_module_System_Collections_Concurrent_info);
    mono_aot_register_module(mono_aot_module_System_Collections_Immutable_info);
    mono_aot_register_module(mono_aot_module_System_Linq_info);
    mono_aot_register_module(mono_aot_module_System_Private_CoreLib_info);
    mono_aot_register_module(mono_aot_module_System_Private_Xml_info);
    mono_aot_register_module(mono_aot_module_System_Text_Json_info);
    mono_aot_register_module(mono_aot_module_System_Text_RegularExpressions_info);
    /* END HYBRID BCL AOT REGISTER */
    svpc_probe("[P4] AOT modules registered", false);

    mono_jit_set_aot_mode(MONO_AOT_MODE_NORMAL);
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
    svpc_harmony_init();
    svpc_nx_bridge_set_nro_path(argc > 0 ? argv[0] : NULL);
    svpc_nx_bridge_init();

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
    svpc_nx_bridge_shutdown();
    application_terminate();
    return 0;
}


