using System.Net.Http;
using System.Reflection;
using RetroArr.Api.V3.Gog;
using RetroArr.Core.Configuration;
using RetroArr.Core.Data;
using RetroArr.Core.Games;
using RetroArr.Core.MetadataSource.Gog;

namespace RetroArr.Core.Test.Gog
{
    // GogController whose GOG answers come from a handler
    internal sealed class FakeGogController : GogController
    {
        private readonly HttpMessageHandler _gog;

        public FakeGogController(ConfigurationService config, RetroArrDbContext context, IGameRepository games, HttpMessageHandler gog)
            : base(config, context, games) => _gog = gog;

        protected override GogClient CreateClient(string? refreshToken)
        {
            var client = new GogClient(refreshToken);
            typeof(GogClient).GetField("_httpClient", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(client, new HttpClient(_gog));
            return client;
        }
    }
}
