using Microsoft.EntityFrameworkCore;

namespace Tokueue.Data.Postgres;

public sealed class TokueueDbContext(DbContextOptions<TokueueDbContext> options) : DbContext(options);
