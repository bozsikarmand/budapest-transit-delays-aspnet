using Kfg.Core;
using Kfg.Core.Data;
using Kfg.Web;
using Kfg.Web.Components;
using Kfg.Web.Infrastructure;
using Kfg.Web.Reports;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Kfg")
    ?? throw new InvalidOperationException("ConnectionStrings:Kfg hianyzik");

builder.Services.AddKfgCore(connectionString);
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<I18n>();
builder.Services.AddScoped<ReportQueries>();
builder.Services.AddScoped<CsvExport>();
builder.Services.AddScoped<AiAssistant>();
builder.Services.AddAntiforgery(o => o.HeaderName = "X-CSRF-TOKEN");
builder.Services.AddRazorComponents();
builder.Services.AddProblemDetails();
// Hungarian text as UTF-8, not &#x..; entities
// (AddWebEncoders registers the HtmlEncoder the component renderer resolves; Configure alone is not enough)
builder.Services.AddWebEncoders(o =>
    o.TextEncoderSettings = new System.Text.Encodings.Web.TextEncoderSettings(System.Text.Unicode.UnicodeRanges.All));

var app = builder.Build();

if (!app.Environment.IsEnvironment("Testing"))
{
    await app.Services.GetRequiredService<Migrator>().MigrateAsync();
    app.Services.GetRequiredService<KfgSeeder>().SeedFromEnvironment();
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAntiforgery();
app.MapStaticAssets();
app.MapKfgEndpoints();
app.MapRazorComponents<App>();

await app.RunAsync();

public partial class Program;
