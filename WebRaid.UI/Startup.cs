using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using WebRaid.Node.Lokal;
using WebRaid.Node.Raid;
using WebRaid.Node.WebDav;
using WebRaid.VDS;
using WebRaid.WebDavServer;

namespace WebRaid.UI
{
    public class Startup
    {
        public Startup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }

        // This method gets called by the runtime. Use this method to add services to the container.
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddWebRaidLokalNodes(Configuration);
            services.AddWebRaidWebDavNodes(Configuration);
            services.AddWebRaidRaidNode(Configuration);
            services.AddWebRaidDateisystem();
            services.AddSingleton(Configuration.GetSection("WebDav").Get<WebDavOptionen>() ?? new WebDavOptionen());

            services.AddSingleton(sp =>
            {
                var pruefung = Configuration.GetSection("Pruefung").Get<PruefOptionen>() ?? new PruefOptionen();
                if (string.IsNullOrWhiteSpace(pruefung.ZustandsDatei))
                {
                    pruefung.ZustandsDatei = Path.Combine(sp.GetRequiredService<RaidKonfiguration>().DatenordnerPfad, "letzte-pruefung.txt");
                }
                return pruefung;
            });
            services.AddHostedService<Pruefdienst>();
            services.AddHostedService<LaufwerkVerbinder>();
        }

        // ReSharper disable once UnusedMember.Global, This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app)
        {
            // Beim Start prüfen, ob Schlüssel und Knoten passen, statt erst beim ersten Zugriff
            app.ApplicationServices.GetRequiredService<RaidDateisystem>();
            app.UseWebRaidWebDav();
        }
    }
}
