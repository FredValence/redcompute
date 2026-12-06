using RedCompute.Core.Storage;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>
/// A fact that writes a job output through <c>/{slug}/generate</c>. The output folder is resolved once per process
/// from <c>REDCOMPUTE_DATA_ROOT</c>; without it that is the real data folder of whoever runs the suite, which a test
/// must not fill. It is skipped there and runs when the variable points at a throwaway folder.
/// </summary>
public sealed class RelocatedStorageFactAttribute : FactAttribute
{
    public RelocatedStorageFactAttribute()
    {
        if (!ComputeStorage.Current.IsRelocated)
            Skip = $"writes job outputs: set {ComputeStorage.DataRootVariable} to a throwaway folder to run it";
    }
}
