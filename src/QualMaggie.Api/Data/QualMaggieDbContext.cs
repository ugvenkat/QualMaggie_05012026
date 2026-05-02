using Microsoft.EntityFrameworkCore;
using QualMaggie.Api.Data.Entities;

namespace QualMaggie.Api.Data;

public sealed class QualMaggieDbContext : DbContext
{
    public QualMaggieDbContext(DbContextOptions<QualMaggieDbContext> options)
        : base(options) { }

    public DbSet<Ticker> Tickers => Set<Ticker>();
    public DbSet<TickerFundamentals> TickerFundamentals => Set<TickerFundamentals>();

    public DbSet<PriceData> PriceData => Set<PriceData>();
    public DbSet<BacktestRun> BacktestRuns => Set<BacktestRun>();
    public DbSet<Trade> Trades => Set<Trade>();
    public DbSet<OpenPosition> OpenPositions => Set<OpenPosition>();
    public DbSet<Blacklist> Blacklist => Set<Blacklist>();
    public DbSet<PortfolioSnapshot> PortfolioSnapshots => Set<PortfolioSnapshot>();
    public DbSet<PerformanceReport> PerformanceReports => Set<PerformanceReport>();
    public DbSet<EarningsDate> EarningsDates => Set<EarningsDate>();
    public DbSet<MacroEventDate> MacroEventDates => Set<MacroEventDate>();
    public DbSet<ErrorLogEntry> ErrorLog => Set<ErrorLogEntry>();
    public DbSet<SettingsChangeLogEntry> SettingsChangeLog => Set<SettingsChangeLogEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // ---------- Foreign keys ----------

        modelBuilder.Entity<PriceData>()
            .HasOne(p => p.Ticker)
            .WithMany(t => t.PriceData)
            .HasForeignKey(p => p.TickerId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<TickerFundamentals>()
			.HasOne(f => f.Ticker)
			.WithOne()
			.HasForeignKey<TickerFundamentals>(f => f.TickerId)
			.OnDelete(DeleteBehavior.Cascade);


        modelBuilder.Entity<Trade>()
            .HasOne(t => t.Ticker)
            .WithMany()
            .HasForeignKey(t => t.TickerId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<Trade>()
            .HasOne(t => t.BacktestRun)
            .WithMany(r => r.Trades)
            .HasForeignKey(t => t.BacktestRunId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<OpenPosition>()
            .HasOne(p => p.Ticker)
            .WithMany()
            .HasForeignKey(p => p.TickerId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<OpenPosition>()
            .HasOne(p => p.BacktestRun)
            .WithMany(r => r.OpenPositions)
            .HasForeignKey(p => p.BacktestRunId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<Blacklist>()
            .HasOne(b => b.Ticker)
            .WithMany()
            .HasForeignKey(b => b.TickerId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<Blacklist>()
            .HasOne(b => b.BacktestRun)
            .WithMany()
            .HasForeignKey(b => b.BacktestRunId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<PortfolioSnapshot>()
            .HasOne(s => s.BacktestRun)
            .WithMany(r => r.Snapshots)
            .HasForeignKey(s => s.BacktestRunId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<PerformanceReport>()
            .HasOne(r => r.BacktestRun)
            .WithMany()
            .HasForeignKey(r => r.BacktestRunId)
            .OnDelete(DeleteBehavior.Cascade);

// ---------- Useful indexes (in addition to PKs) ----------

		modelBuilder.Entity<Ticker>()
			.HasIndex(t => t.Symbol)
			.IsUnique()
			.HasDatabaseName("IX_Tickers_Symbol");

		modelBuilder.Entity<PriceData>()
			.HasIndex(p => new { p.TickerId, p.TradeDate })
			.IsUnique()
			.HasDatabaseName("IX_PriceData_TickerId_TradeDate");

		modelBuilder.Entity<Trade>()
			.HasIndex(t => t.BacktestRunId)
			.HasDatabaseName("IX_Trades_BacktestRunId");

		modelBuilder.Entity<OpenPosition>()
			.HasIndex(p => p.BacktestRunId)
			.HasDatabaseName("IX_OpenPositions_BacktestRunId");

		modelBuilder.Entity<EarningsDate>()
			.HasIndex(e => new { e.Symbol, e.Date })
			.HasDatabaseName("IX_EarningsDates_Symbol_Date");

		modelBuilder.Entity<ErrorLogEntry>()
			.HasIndex(e => e.OccurredAt)
			.IsDescending()
			.HasDatabaseName("IX_ErrorLog_OccurredAt");

		modelBuilder.Entity<ErrorLogEntry>()
			.HasIndex(e => e.CorrelationId)
			.HasDatabaseName("IX_ErrorLog_CorrelationId");

		modelBuilder.Entity<SettingsChangeLogEntry>()
			.HasIndex(e => e.ChangedAt)
			.IsDescending()
			.HasDatabaseName("IX_SettingsChangeLog_ChangedAt");


// ---------- Default values ----------

		modelBuilder.Entity<Ticker>()
			.Property(t => t.IsActive)
			.HasDefaultValue(true);

		modelBuilder.Entity<Ticker>()
			.Property(t => t.CreatedAt)
			.HasDefaultValueSql("SYSUTCDATETIME()");

		modelBuilder.Entity<PriceData>()
			.Property(p => p.CreatedAt)
			.HasDefaultValueSql("SYSUTCDATETIME()");

		modelBuilder.Entity<TickerFundamentals>()
            .Property(f => f.LastUpdatedAt)
            .HasDefaultValueSql("SYSUTCDATETIME()");

        modelBuilder.Entity<BacktestRun>()
			.Property(r => r.CreatedAt)
			.HasDefaultValueSql("SYSUTCDATETIME()");

		modelBuilder.Entity<BacktestRun>()
			.Property(r => r.Status)
			.HasDefaultValue("Running");

		modelBuilder.Entity<Trade>()
			.Property(t => t.CreatedAt)
			.HasDefaultValueSql("SYSUTCDATETIME()");

		modelBuilder.Entity<OpenPosition>()
			.Property(p => p.LastUpdated)
			.HasDefaultValueSql("SYSUTCDATETIME()");

		modelBuilder.Entity<OpenPosition>()
			.Property(p => p.PartialSoldShares)
			.HasDefaultValue(0);

		modelBuilder.Entity<Blacklist>()
			.Property(b => b.IsActive)
			.HasDefaultValue(true);

		modelBuilder.Entity<Blacklist>()
			.Property(b => b.CreatedAt)
			.HasDefaultValueSql("SYSUTCDATETIME()");

		modelBuilder.Entity<PortfolioSnapshot>()
			.Property(s => s.CreatedAt)
			.HasDefaultValueSql("SYSUTCDATETIME()");

		modelBuilder.Entity<PerformanceReport>()
			.Property(r => r.CreatedAt)
			.HasDefaultValueSql("SYSUTCDATETIME()");			
		
		modelBuilder.Entity<ErrorLogEntry>()
			.Property(e => e.OccurredAt)
			.HasDefaultValueSql("SYSUTCDATETIME()");			
			
		modelBuilder.Entity<SettingsChangeLogEntry>()
			.Property(e => e.ChangedAt)
			.HasDefaultValueSql("SYSUTCDATETIME()");			
	}
}