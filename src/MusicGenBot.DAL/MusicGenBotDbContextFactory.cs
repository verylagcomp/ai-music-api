using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace MusicGenBot.DAL;

public class MusicGenBotDbContextFactory : IDesignTimeDbContextFactory<MusicGenBotDbContext>
{
    public MusicGenBotDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<MusicGenBotDbContext>()
            .UseSqlServer("Server=.;Database=MusicGenBot;Trusted_Connection=True;")
            .Options;

        return new MusicGenBotDbContext(options);
    }
}
