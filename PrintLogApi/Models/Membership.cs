using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PrintLogApi.Models;

/// <summary>A user's role in a workspace. One row per (workspace, user).</summary>
public class Membership
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long Id { get; set; }

    public long WorkspaceId { get; set; }
    public Workspace Workspace { get; set; } = null!;

    public long UserId { get; set; }
    public User User { get; set; } = null!;

    public WorkspaceRole Role { get; set; }

    public DateTime JoinedAt { get; set; }

    public long? InvitedById { get; set; }
    public User? InvitedBy { get; set; }

    /// <summary>Whether printer events in this workspace notify this member.</summary>
    public bool NotifyPrinterEvents { get; set; }
}
