using System.ComponentModel;
using System.Diagnostics;

namespace WindowRelay;

// Scope changes to our own process and the active receive-only session.
internal sealed class ReceiverScheduling : IDisposable
{
    readonly Process process = Process.GetCurrentProcess();
    readonly ProcessPriorityClass originalPriority;
    readonly nint originalMask;
    readonly nint mask;
    bool changedPriority;
    bool changedMask;
    public ReceiverScheduling(bool pin)
    {
        try
        {
            originalPriority = process.PriorityClass;
            if (originalPriority == ProcessPriorityClass.Normal)
            {
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
                changedPriority = true;
            }
            if (!pin) return;
            originalMask = process.ProcessorAffinity;
            if (originalMask == 0) throw new NotSupportedException("No single processor group is available.");
            int last = System.Numerics.BitOperations.Log2((ulong)(nuint)originalMask);
            mask = (nint)(1UL << last);
            process.ProcessorAffinity = mask;
            changedMask = true;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        try
        {
            if (changedMask && process.ProcessorAffinity == mask) process.ProcessorAffinity = originalMask;
        }
        catch (Win32Exception) { }
        try
        {
            if (changedPriority && process.PriorityClass == ProcessPriorityClass.BelowNormal) process.PriorityClass = originalPriority;
        }
        catch (Win32Exception) { }
        process.Dispose();
    }
}
