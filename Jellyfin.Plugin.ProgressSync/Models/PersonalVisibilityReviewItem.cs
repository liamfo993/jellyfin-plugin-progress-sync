using System;

namespace Jellyfin.Plugin.ProgressSync.Models;

/// <summary>Music item awaiting administrator review.</summary>
/// <param name="ItemId">The Jellyfin item identifier.</param>
/// <param name="ItemName">The recorded name.</param>
/// <param name="ItemType">The recorded item type.</param>
/// <param name="HideCount">The number of selected users who hid it when queued.</param>
public sealed record PersonalVisibilityReviewItem(Guid ItemId, string ItemName, string ItemType, int HideCount);
