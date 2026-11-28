namespace PCPorter.Migration.Tests;

public class ProjectTests
{
    [Fact]
    public void The_migration_project_loads()
    {
        Assert.Equal("files", MigrationIds.Files);
        Assert.Equal("PCPorter.Migration", typeof(MigrationIds).Assembly.GetName().Name);
    }
}
