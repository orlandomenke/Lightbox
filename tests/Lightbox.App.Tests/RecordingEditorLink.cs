using Lightbox.App.Services;

namespace Lightbox.App.Tests;

/// <summary>Stands in for the open Unity Editor in dialog tests: records what it was asked to refresh.</summary>
internal sealed class RecordingEditorLink(UnityRefreshOutcome outcome = UnityRefreshOutcome.NoEditor) : IUnityEditorLink
{
    public List<string> Refreshed { get; } = [];

    public Task<UnityRefresh> Refresh(string gameRoot, CancellationToken ct = default)
    {
        Refreshed.Add(gameRoot);
        return Task.FromResult(outcome switch
        {
            UnityRefreshOutcome.Refreshed => UnityRefresh.Done,
            UnityRefreshOutcome.Failed => UnityRefresh.Refused("the Editor said no"),
            _ => UnityRefresh.None,
        });
    }
}
