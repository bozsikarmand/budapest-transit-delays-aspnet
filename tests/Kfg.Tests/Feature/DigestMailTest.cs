using Kfg.Core.Data;
using Kfg.Core.Metrics;
using Kfg.Tests.Support;

namespace Kfg.Tests.Feature;

/// <summary>Daily digest e-mail (DIGEST_MAIL_TO), port of tests/Feature/DigestMailTest.php with a recording IDigestMailer.</summary>
public class DigestMailTest : DbTestBase
{
    public DigestMailTest(PostgresFixture fixture) : base(fixture)
    {
        InsertRoute("R46", "4-6", 0, choose: true);

        // the digest summarises YESTERDAY - the agg row goes there
        Exec(
            """
            insert into kfg_agg_route_day (route_id, nap, obs_count, median_delay_s, p90_delay_s, pct_gt5, score)
            values ('R46', @tegnap, 100, 60, 120, 2.0, 95.0)
            """,
            new { tegnap = Nap.AddDays(-1) });
    }

    [Fact]
    public async Task Digest_email_sent_when_recipient_configured()
    {
        Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DIGEST_MAIL_TO")), "DIGEST_MAIL_TO must not be set in the test environment");
        Get<KfgConfig>().Set("DIGEST_MAIL_TO", "digest@example.com");

        await Get<MetricsBuilder>().BuildDigestAsync();

        var mail = Assert.Single(Mailer.Sent);
        Assert.Equal("digest@example.com", mail.To);
        Assert.Contains("4-6", mail.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Digest_email_skipped_without_recipient()
    {
        await Get<MetricsBuilder>().BuildDigestAsync();

        Assert.Empty(Mailer.Sent);
    }
}
