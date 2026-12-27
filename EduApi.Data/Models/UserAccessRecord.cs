using System.ComponentModel.DataAnnotations;
namespace EduApi.Data.Models;
public class UserAccessRecord
{
    [Key] public string Id { get; set; } = "";
    public string Subject { get; set; } = "";
    /// Record type: key, session, grant or snapshot.
    public string Kind { get; set; } = "";
    /// Note written by the user. It has no effect on access.
    public string Purpose { get; set; } = "";
    public string Name { get; set; } = "";
    public string Scopes { get; set; } = "";
    public string Digest { get; set; } = "";
    public string ParentId { get; set; } = "";
    public string ProtectedSecret { get; set; } = "";
    public string Payload { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
}
