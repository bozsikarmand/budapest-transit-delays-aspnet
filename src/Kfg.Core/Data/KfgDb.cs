using Npgsql;

namespace Kfg.Core.Data;

/// <summary>Single entry point to the PostgreSQL database (pooled data source).</summary>
public sealed class KfgDb
{
    public KfgDb(NpgsqlDataSource dataSource)
    {
        DapperSetup.Init();
        DataSource = dataSource;
    }

    public NpgsqlDataSource DataSource { get; }

    public NpgsqlConnection Open() => DataSource.OpenConnection();

    public ValueTask<NpgsqlConnection> OpenAsync(CancellationToken ct = default) =>
        DataSource.OpenConnectionAsync(ct);
}
