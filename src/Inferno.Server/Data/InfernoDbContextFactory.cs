using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Inferno.Server.Data;

public sealed class InfernoDbContextFactory : IDesignTimeDbContextFactory<InfernoDbContext>
{
    public InfernoDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<InfernoDbContext>()
            .UseSqlite("Data Source=inferno-design.db")
            .Options;
        return new InfernoDbContext(options);
    }
}
