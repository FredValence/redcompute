using RedCompute.Core.Jobs;

namespace RedCompute.PluginSdk;

/// <summary>Server-stamped provenance for provider modes that require a person to drive each turn.</summary>
public static class SessionPersonInput
{
    private const string Kind = "compute-person-input";
    private static readonly AsyncLocal<JobProvenance?> Scope = new();

    public static JobProvenance? Current => Scope.Value;

    public static IDisposable Push(JobProvenance provenance)
    {
        var previous = Scope.Value;
        Scope.Value = provenance;
        return new Restore(previous);
    }

    private sealed class Restore(JobProvenance? previous) : IDisposable
    {
        public void Dispose() => Scope.Value = previous;
    }

    public static JobProvenance Stamp(JobProvenance provenance, bool personPresent)
    {
        var context = provenance.Context.Where(reference => reference.Kind != Kind).ToList();
        if (personPresent) context.Add(new JobContextReference(Kind, "direct"));
        return provenance with { Context = context };
    }

    public static bool IsDirect(JobProvenance provenance, string? owner)
        => owner is not null && provenance.OnBehalfOf.Kind == "user" && provenance.OnBehalfOf.Id == owner
            && provenance.Cause is not (JobCauses.Agent or JobCauses.App or JobCauses.OtherPerson)
            && provenance.Context.Any(reference => reference.Kind == Kind && reference.Id == "direct");
}

/// <summary>A persistent provider's additional input gate, checked for every item before queue delivery.</summary>
public interface ISessionPersonInputPolicy
{
    bool AllowsInput(string sessionId, JobProvenance provenance);
}
