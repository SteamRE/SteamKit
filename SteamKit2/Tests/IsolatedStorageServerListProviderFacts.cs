using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using SteamKit2;
using SteamKit2.Discovery;
using Xunit;

namespace Tests
{
    public class IsolatedStorageServerListProviderFacts
    {
        public IsolatedStorageServerListProviderFacts()
        {
            isolatedStorageProvider = new IsolatedStorageServerListProvider();
        }

        readonly IsolatedStorageServerListProvider isolatedStorageProvider;

        [Fact]
        public async Task ReadsUpdatedServerList()
        {
            await isolatedStorageProvider.UpdateServerListAsync(new List<ServerRecord>()
            {
                ServerRecord.CreateServer("127.0.0.1", 1234, ProtocolTypes.WebSocket),
                ServerRecord.CreateServer("127.0.0.2", 4321, ProtocolTypes.WebSocket)
            });

            var servers = await isolatedStorageProvider.FetchServerListAsync();

            Assert.Equal(2, servers.Count());
            Assert.Equal("127.0.0.1", servers.First().GetHost());
            Assert.Equal(1234, servers.First().GetPort());
            Assert.Equal(ProtocolTypes.WebSocket, servers.First().ProtocolTypes);

            await isolatedStorageProvider.UpdateServerListAsync(new List<ServerRecord>());
        }
    }
}
