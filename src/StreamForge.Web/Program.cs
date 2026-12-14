using System.Security.Claims;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Identity.Web;
using Microsoft.Identity.Web.UI;
using StreamForge.Web.Components;
using StreamForge.Web.Services;

var builder = WebApplication.CreateBuilder(args);

if (!string.IsNullOrEmpty(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
    builder.Services.AddOpenTelemetry().UseAzureMonitor();

// Episode 10: sign-in with Microsoft Entra External ID (first 50,000 monthly users free).
// Without it (locally) there's a development-only "sign in as a demo creator" button.
var entra = builder.Configuration["AzureAd:ClientId"] is { Length: > 0 };
if (entra)
{
    builder.Services.AddAuthentication(Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectDefaults.AuthenticationScheme)
        .AddMicrosoftIdentityWebApp(builder.Configuration.GetSection("AzureAd"));
    builder.Services.AddControllersWithViews().AddMicrosoftIdentityUI();
}
else
{
    builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie(o => o.LoginPath = "/");
}
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

builder.Services.AddHttpClient<ApiClient>(c => c.BaseAddress = new Uri((builder.Configuration["Services:Api"] ?? "http://localhost:5301").TrimEnd('/') + "/"));
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddHealthChecks();

var app = builder.Build();
if (!app.Environment.IsDevelopment()) app.UseExceptionHandler("/Error", createScopeForErrors: true);

app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

if (entra) app.MapControllers();
else if (app.Environment.IsDevelopment() || app.Configuration["Demo:AllowDemoSignIn"] == "true")
{
    // Local only: pretend to be a creator so uploads and live streaming can be tried without Entra.
    app.MapGet("/dev/signin", async (HttpContext ctx) =>
    {
        var id = new ClaimsIdentity([new(ClaimTypes.NameIdentifier, "dev-creator"), new(ClaimTypes.Name, "Demo Creator")],
                                    CookieAuthenticationDefaults.AuthenticationScheme);
        await ctx.SignInAsync(new ClaimsPrincipal(id));
        return Results.Redirect("/studio");
    });
    app.MapGet("/dev/signout", async (HttpContext ctx) => { await ctx.SignOutAsync(); return Results.Redirect("/"); });
}

if (app.Configuration["Dev:Proxy"] == "true") { app.UseWebSockets(); app.MapDevProxy(); }   // Codespaces only

app.MapHealthChecks("/health");
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();
