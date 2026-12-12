using System.Collections.Generic;

namespace Jellyfin.Plugin.ProgressSync.Models;

/// <summary>Administrator settings and pending music deletion reviews.</summary>
/// <param name="Users">Available users.</param>
/// <param name="Settings">Current settings.</param>
/// <param name="ReviewItems">Items awaiting review.</param>
public sealed record PersonalVisibilityAutomationResponse(
    IReadOnlyList<AdminUserDto> Users,
    PersonalVisibilityAutomationSettings Settings,
    IReadOnlyList<PersonalVisibilityReviewItem> ReviewItems);
