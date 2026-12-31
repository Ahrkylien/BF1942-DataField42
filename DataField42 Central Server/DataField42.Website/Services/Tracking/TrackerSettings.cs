using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace DataField42.Website.Services.Tracking;

/// <summary>
/// The tracker's settings an admin can change while the site runs.
/// </summary>
public sealed class TrackerSettings
{
    /// <summary>
    /// How far back round starts are counted, in minutes.
    /// </summary>
    [Range(1, 1440)]
    public int WindowMinutes { get; init; } = 120;

    /// <summary>
    /// The number of round starts within the window from which a server is unhealthy.
    /// </summary>
    [Range(2, 1000)]
    public int UnhealthyRoundStarts { get; init; } = 30;

    [JsonIgnore]
    public TimeSpan Window => TimeSpan.FromMinutes(WindowMinutes);

    public bool IsUnhealthy(int roundStarts) => roundStarts >= UnhealthyRoundStarts;
}
