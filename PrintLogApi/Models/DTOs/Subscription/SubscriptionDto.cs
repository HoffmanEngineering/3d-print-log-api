namespace PrintLogApi.Models.DTOs.Subscription;

public class SubscriptionDto
{
    public string? Status { get; set; }
    public string? Plan { get; set; }
    public DateTimeOffset? CurrentPeriodEnd { get; set; }
    public bool CancelAtPeriodEnd { get; set; }
    public bool IsPro { get; set; }
    /// <summary>
    /// Images allowed per print, per filament, per printer and per project. One cap governs all four.
    /// </summary>
    public int MaxImages { get; set; }

    /// <summary>
    /// Kept for wire compatibility with clients that predate <see cref="MaxImages"/>.
    /// Always carries the same value.
    /// </summary>
    public int MaxImagesPerPrint { get; set; }
    public int MaxFilesPerPrint { get; set; }
    public long MaxFileStorageBytes { get; set; }

    /// <summary>Null only when the caller asked to leave it out (`includeStorage=false`).</summary>
    public long? UsedFileStorageBytes { get; set; }
}
