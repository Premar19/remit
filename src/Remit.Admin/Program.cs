using Microsoft.EntityFrameworkCore;
using Remit.Admin.Components;
using Remit.Admin.Services;
using Remit.Infrastructure;
using Remit.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Remit")
    ?? throw new InvalidOperationException(
        "Connection string 'Remit' is not configured. Set ConnectionStrings__Remit " +
        "or add it with 'dotnet user-secrets set \"ConnectionStrings:Remit\" \"...\"'.");

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// A factory, not a scoped DbContext: the dashboard refreshes on a timer thread, so
// each query takes its own short-lived context rather than sharing one across threads.
builder.Services.AddDbContextFactory<RemitDbContext>(options => options.UseSqlServer(connectionString));

builder.Services.AddSingleton(TimeProvider.System);

// The admin only reads the database and republishes dead letters; it does not run the
// pipeline. Messaging is registered purely so the replay button can publish.
builder.Services.AddRemitMessaging(builder.Configuration);

builder.Services.AddScoped<DashboardQueries>();
builder.Services.AddScoped<ReplayService>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();
app.UseAntiforgery();
app.MapStaticAssets();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
