using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using WebRaid.WebDavServer;

namespace WebRaid.Verwaltung
{
    /// <summary>
    /// Einbindung in ASP.NET Core
    /// </summary>
    public static class Initialisierung
    {
        /// <summary>
        /// Registriert <see cref="EinstellungsSpeicher"/> und <see cref="RaidHalter"/> (auch als <see cref="IDateisystemQuelle"/>
        /// und als Hintergrunddienst, der das RAID beim Start aufbaut)
        /// </summary>
        public static IServiceCollection AddWebRaidVerwaltung(this IServiceCollection services, IConfiguration konfiguration)
        {
            services.AddHttpClient();
            services.AddSingleton(new EinstellungsSpeicher(EinstellungsSpeicher.StandardPfad(konfiguration)));
            services.AddSingleton<RaidHalter>();
            services.AddSingleton<IDateisystemQuelle>(s => s.GetRequiredService<RaidHalter>());
            services.AddHostedService(s => s.GetRequiredService<RaidHalter>());
            return services;
        }

        /// <summary>Stellt die Verwaltungsoberfläche unter <see cref="VerwaltungsMiddleware.Basis"/> bereit</summary>
        public static IApplicationBuilder UseWebRaidVerwaltung(this IApplicationBuilder app) =>
            app.Map(VerwaltungsMiddleware.Basis, a => a.UseMiddleware<VerwaltungsMiddleware>());
    }
}
