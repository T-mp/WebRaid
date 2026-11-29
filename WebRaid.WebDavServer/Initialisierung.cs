using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace WebRaid.WebDavServer
{
    /// <summary>
    /// Einbindung in ASP.NET Core
    /// </summary>
    public static class Initialisierung
    {
        /// <summary>
        /// Beantwortet alle Anfragen per WebDAV aus dem registrierten <see cref="VDS.RaidDateisystem"/>.
        /// Als letzter Schritt der Pipeline gedacht.
        /// </summary>
        public static IApplicationBuilder UseWebRaidWebDav(this IApplicationBuilder app, WebDavOptionen optionen = null) =>
            app.UseMiddleware<WebDavMiddleware>(optionen ?? app.ApplicationServices.GetService<WebDavOptionen>() ?? new WebDavOptionen());
    }
}
