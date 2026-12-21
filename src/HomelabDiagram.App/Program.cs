using HomelabDiagram.App;
using HomelabDiagram.App.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(_ => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
builder.Services.AddLocalization();
builder.Services.AddSingleton<EditorState>();
builder.Services.AddScoped<JsBridge>();
builder.Services.AddScoped<IconService>();
builder.Services.AddScoped<ExportService>();
builder.Services.AddScoped<ProjectFiles>();
builder.Services.AddScoped<McpBridge>();
builder.Services.AddScoped<CollabService>();

var host = builder.Build();
var js = host.Services.GetRequiredService<Microsoft.JSInterop.IJSRuntime>();
await BuildInfo.InitAsync(js);   // the preview's storage names, before the language is read
await Languages.ApplyStoredAsync(js);
await host.RunAsync();
