using EduApi.Data;
using Microsoft.EntityFrameworkCore;
namespace XAUAT.EduApi.Tests.Services;
public class UserAccessSchemaTests
{
    [Fact]
    public void Should_match_migration_snapshot_when_keys_model_registered()
    {
        using var db = new EduContext(new DbContextOptionsBuilder<EduContext>().UseNpgsql("Host=localhost;Database=unused;Username=unused").Options);
        Assert.False(db.Database.HasPendingModelChanges());
    }
}
