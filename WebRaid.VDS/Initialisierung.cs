using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WebRaid.Node.Raid;

namespace WebRaid.VDS
{
    /// <summary>
    /// Registrierung des Dateisystems
    /// </summary>
    public static class Initialisierung
    {
        /// <summary>
        /// Registriert ein <see cref="RaidDateisystem"/> über dem registrierten <see cref="RaidNode"/>
        /// </summary>
        public static IServiceCollection AddWebRaidDateisystem(this IServiceCollection service) =>
            service.AddSingleton(s => new RaidDateisystem(s.GetRequiredService<RaidNode>(), s.GetRequiredService<ILogger<RaidDateisystem>>()));
    }
}
