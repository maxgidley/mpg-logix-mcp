using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MpgLogix.Core;
using MpgLogix.Server;

var builder = Host.CreateApplicationBuilder(args);

// stdout carries the MCP protocol; every log line must go to stderr.
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

var settings = ServerSettings.FromEnvironment();
_ = Task.Run(() => MpgLogix.Server.Sessions.ProjectSessions.CleanStale(settings.WorkDirectory, TimeSpan.FromDays(7)));
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<MpgLogix.Server.Sessions.ProjectSessions>();
builder.Services.AddSingleton<MpgLogix.Server.Sessions.Confirmations>();
builder.Services.AddSingleton<MpgLogix.Server.Sessions.Approvals>();
var profiles = new MpgLogix.Server.Sessions.ModuleProfiles();
profiles.Warm();
builder.Services.AddSingleton(profiles);

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation { Name = ServerInfo.Name, Version = ServerInfo.Version };
        options.ServerInstructions = ServerInfo.Instructions;
    })
    .WithStdioServerTransport()
    .WithToolsFromAssembly(typeof(ServerInfo).Assembly);

await builder.Build().RunAsync();
