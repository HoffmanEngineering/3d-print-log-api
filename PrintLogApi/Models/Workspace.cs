using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PrintLogApi.Models;

/// <summary>
/// Owns printers, spools, projects and integrations. Every user has exactly one personal workspace
/// (they are its only member, as Owner); shared workspaces have members with roles. See
/// <c>docs/agents/workspaces.md</c>.
/// </summary>
public class Workspace
{
    public const int NameMaxLength = 100;
    public const int SlugMaxLength = 40;
    public const int DescriptionMaxLength = 2000;
    public const int WebsiteMaxLength = 500;
    public const int LocationMaxLength = 100;

    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long Id { get; set; }

    public WorkspaceKind Kind { get; set; }

    [MaxLength(NameMaxLength)]
    public string Name { get; set; } = null!;

    /// <summary>The <c>/w/{slug}</c> URL segment. Shared workspaces only; null for personal ones.</summary>
    [MaxLength(SlugMaxLength)]
    public string? Slug { get; set; }

    /// <summary>
    /// The highest spool number ever handed out in this workspace, deleted spools included
    /// (moved here from <see cref="User.LastSpoolNumber"/>).
    /// </summary>
    public int LastSpoolNumber { get; set; }

    /// <summary>The Pro member whose subscription gives this shared workspace Pro limits.</summary>
    public long? SponsorUserId { get; set; }
    public User? SponsorUser { get; set; }

    /// <summary>Education and nonprofit comp: Pro limits until this instant.</summary>
    public DateTimeOffset? CompedUntil { get; set; }

    public bool IsPublic { get; set; }

    [MaxLength(DescriptionMaxLength)]
    public string? Description { get; set; }

    [MaxLength(WebsiteMaxLength)]
    public string? Website { get; set; }

    [MaxLength(LocationMaxLength)]
    public string? Location { get; set; }

    public DateTime CreatedDate { get; set; }

    public long CreatedById { get; set; }
    public User CreatedBy { get; set; } = null!;

    /// <summary>Set when an Owner deletes a shared workspace; purged 30 days later.</summary>
    public DateTimeOffset? DeletedAt { get; set; }

    public ICollection<Membership>? Memberships { get; set; }
}
