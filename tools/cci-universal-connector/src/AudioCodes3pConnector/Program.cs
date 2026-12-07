using AudioCodes3pConnector;
using AudioCodes3pConnector.Rtp;
using AudioCodes3pConnector.Sip;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Console;

var host = Host.CreateDefaultBuilder(args)
    .ConfigureLogging(logging =>
    {
        logging.AddConsoleFormatter<CallContextFormatter, ConsoleFormatterOptions>();
        logging.AddConsole(o => o.FormatterName = CallContextFormatter.FormatterName);
    })
    .ConfigureServices((context, services) =>
    {
        services.Configure<ConnectorOptions>(context.Configuration.GetSection("Connector"));

        services.AddSingleton<RtpPortAllocator>();
        services.AddSingleton<SipServer>();
        services.AddSingleton<CallSessionManager>();
        services.AddHostedService<ConnectorService>();
    })
    .Build();

await host.RunAsync();
