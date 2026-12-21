using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using Spirectl.Sts2.Core.Protocol;

namespace Spirectl.Sts2.Live;

// The scene watcher acquires this on the game thread when it first tracks a mask and releases it when idle.
internal static class Sts2CrystalSphereMaskHooks
{
    private static Harmony? _harmony;
    private static MethodInfo? _target;
    private static event Action<NCrystalSphereMask>? Changed;

    internal static bool TrySubscribe(Action<NCrystalSphereMask> onChanged)
    {
        if (_harmony is null)
        {
            try
            {
                var target = typeof(NCrystalSphereMask).GetMethod(nameof(NCrystalSphereMask.UpdateMat), [typeof(CrystalSphereCell)])
                    ?? throw new MissingMethodException(nameof(NCrystalSphereMask), nameof(NCrystalSphereMask.UpdateMat));
                var harmony = new Harmony($"spirectl.mirror.crystal-sphere-mask.{Guid.NewGuid():N}");
                harmony.Patch(target, postfix: new HarmonyMethod(typeof(Sts2CrystalSphereMaskHooks), nameof(OnUpdated)));
                _target = target;
                _harmony = harmony;
            }
            catch (Exception exception)
            {
                Sts2CompatibilityReport.Process.Record("hook_install_failed", nameof(Sts2CrystalSphereMaskHooks), exception.Message);
                return false;
            }
        }

        Changed += onChanged;
        return true;
    }

    internal static void Unsubscribe(Action<NCrystalSphereMask> onChanged)
    {
        Changed -= onChanged;
        if (Changed is not null || _harmony is null)
        {
            return;
        }

        try
        {
            _harmony.Unpatch(_target!, HarmonyPatchType.Postfix, _harmony.Id);
            _harmony = null;
            _target = null;
        }
        catch (Exception exception)
        {
            Sts2CompatibilityReport.Process.Record("hook_uninstall_failed", nameof(Sts2CrystalSphereMaskHooks), exception.Message);
        }
    }

    private static void OnUpdated(NCrystalSphereMask __instance)
    {
        try
        {
            Changed?.Invoke(__instance);
        }
        catch (Exception exception)
        {
            Sts2CompatibilityReport.Process.Record("hook_runtime_failed", nameof(Sts2CrystalSphereMaskHooks), exception.Message);
        }
    }
}
