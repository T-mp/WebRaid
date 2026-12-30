using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using WebRaid.VDS;

namespace WebRaid.WebDavServer
{
    /// <summary>
    /// Einbindung in ASP.NET Core
    /// </summary>
    public static class Initialisierung
    {
        /// <summary>
        /// Beantwortet alle Anfragen per WebDAV. Das Dateisystem kommt aus einer registrierten <see cref="IDateisystemQuelle"/>,
        /// sonst aus dem registrierten <see cref="RaidDateisystem"/> mit <paramref name="optionen"/> bzw. den registrierten
        /// <see cref="WebDavOptionen"/>. Als letzter Schritt der Pipeline gedacht.
        /// </summary>
        public static IApplicationBuilder UseWebRaidWebDav(this IApplicationBuilder app, WebDavOptionen optionen = null)
        {
            var quelle = app.ApplicationServices.GetService<IDateisystemQuelle>() ??
                         new FesteDateisystemQuelle(app.ApplicationServices.GetRequiredService<RaidDateisystem>(),
                             optionen ?? app.ApplicationServices.GetService<WebDavOptionen>());
            return app.UseMiddleware<WebDavMiddleware>(quelle);
        }
    }
}
