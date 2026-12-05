using System.ComponentModel.DataAnnotations;

namespace PrintLogApi.Models;

public class UserApiKey : TimestampEntity
{
    // Not the API Key, just the primary key
    public Guid Id { get; set; }

    public User User { get; set; } = null!;
    [Required]
    public long UserId { get; set; }

    /// <summary>Set for a workspace key (acts inside that workspace); null for a user key (acts as its user).</summary>
    public long? WorkspaceId { get; set; }
    public Workspace? Workspace { get; set; }

    [Required]
    [StringLength(100)]
    public string HashedKey { get; set; } = null!;

    [Required]
    [StringLength(16)]
    public string HashAlgorithm { get; set; } = null!;

    [StringLength(1000)]
    public string? Description { get; set; }

    public bool IsDeleted { get; set; }

    /// <summary>
    /// The date that the api key was last used.
    /// </summary>
    public DateTimeOffset? LastUsed { get; set; }
}
