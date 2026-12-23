using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using SPTushonka.Reflection.Patching;

// A different assembly from the calling patch, so attribution must split the costs.
public sealed class InnerPatch : ModulePatch
{
    public static bool Throw;
    public static bool NoAlloc;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Inner() { }

    protected override MethodBase GetTargetMethod() => typeof(InnerPatch).GetMethod(nameof(Inner))!;

    [PatchPrefix]
    private static void Prefix()
    {
        if (Throw) throw new InvalidOperationException("fixture");
        if (!NoAlloc) GC.KeepAlive(new byte[8192]);
    }
}
