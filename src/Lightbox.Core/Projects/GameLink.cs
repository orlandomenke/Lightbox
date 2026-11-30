using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lightbox.Core.Projects;

/// <summary>
/// That a project draws for a game, and which engine's (Q300). <b>Not where the
/// game is</b> (Q302): that folder is the artist's, kept in their own settings
/// on each machine, so a project shared or committed to a game's repository
/// publishes no path and cannot point anyone's Lightbox anywhere (Q303).
/// </summary>
/// <remarks>
/// Documents opened from the game store paths relative to its folder only, so
/// the same project works on every machine once each artist has linked their
/// own copy.
/// </remarks>
public sealed class GameLink
{
    /// <summary>Keys a newer build wrote, carried through untouched (Q230).</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; set; }

    /// <summary>The engine whose project this is. "unity" is the only one so far.</summary>
    public string Engine { get; set; } = "unity";
}
