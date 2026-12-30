using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using WebRaid.Verwaltung;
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
            // Konten, RAID und Dateisystem baut der RaidHalter aus appsettings.json und den Einstellungen der Verwaltung;
            // fehlt noch etwas (Schlüssel, Konten), läuft nur die Verwaltungsoberfläche
            services.AddWebRaidVerwaltung(Configuration);

            services.AddSingleton(sp =>
            {
                var pruefung = Configuration.GetSection("Pruefung").Get<PruefOptionen>() ?? new PruefOptionen();
                var halter = sp.GetRequiredService<RaidHalter>();
                if (halter.Einstellungen.PruefIntervallTage is { } tage) pruefung.IntervallTage = tage;
                if (string.IsNullOrWhiteSpace(pruefung.ZustandsDatei))
                {
                    pruefung.ZustandsDatei = Path.Combine(halter.RaidKonfiguration.DatenordnerPfad, "letzte-pruefung.txt");
                }
                return pruefung;
            });
            services.AddSingleton<Pruefdienst>();
            services.AddHostedService(sp => sp.GetRequiredService<Pruefdienst>());
            services.AddHostedService<LaufwerkVerbinder>();
        }

        // ReSharper disable once UnusedMember.Global, This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app)
        {
            app.UseWebRaidVerwaltung();
            app.UseWebRaidWebDav();
        }
    }
}
