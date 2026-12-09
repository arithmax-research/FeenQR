using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Client;
using FeenQR.Core.Terminal;
using MudBlazor.Services;
using System.Text.Json;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(sp => new HttpClient
{
    BaseAddress = new Uri(builder.HostEnvironment.BaseAddress),
    Timeout = TimeSpan.FromMinutes(10)
});
builder.Services.AddMudServices();
builder.Services.AddScoped<Client.Services.FeenChatService>();
builder.Services.AddScoped<SymbolLinkBus>();
builder.Services.AddScoped<PushpinCollection>();
builder.Services.AddScoped<ActionRegistry>();
builder.Services.AddScoped<CommandParser>();
builder.Services.AddScoped<Client.Services.TerminalShellState>();

builder.Services.Configure<JsonSerializerOptions>(options =>
{
    options.PropertyNameCaseInsensitive = true;
    options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals;
});

await builder.Build().RunAsync();
