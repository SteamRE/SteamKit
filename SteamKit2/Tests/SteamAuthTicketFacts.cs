using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;
using SteamKit2.Discovery;
using SteamKit2.Internal;
using Xunit;

namespace Tests;

public class SteamAuthTicketFacts
{
    static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds( 5 );

    [Fact]
    public async Task RepeatedSessionsTrackSequenceAndCancelDisposedTicket()
    {
        const uint appId = 440;
        var ct = TestContext.Current.CancellationToken;

        using var fixture = new Fixture();
        var server = await fixture.ConnectAndLogOnAsync( tokenCount: 5, ct );
        var auth = fixture.Client.GetRequiredHandler<SteamAuthTicket>();

        // 1st session
        var ticket1Task = auth.GetAuthSessionTicket( appId );
        await fixture.HandleOwnershipTicketRequestAsync( server, appId, ct );

        var list1 = await fixture.ReadClientProtoAsync<CMsgClientAuthList>( server, EMsg.ClientAuthList, ct );
        Assert.Equal( 0u, list1.Body.last_request_seq );
        Assert.Equal( 0u, list1.Body.last_request_seq_from_server );
        Assert.Equal( 1u, list1.Body.message_sequence );
        Assert.Equal( 4u, list1.Body.tokens_left );
        Assert.Equal( [ appId ], list1.Body.app_ids );
        var crc1 = Assert.Single( list1.Body.tickets ).ticket_crc;

        await fixture.SendAuthListAckAsync( server, messageSequence: 1, [ appId ], [ crc1 ], ct );
        var ticket1 = await ticket1Task.WaitAsync( WaitTimeout, ct );

        // Disposing ticket1 must remove crc1 from TicketsByGame and send an empty list for appId
        ticket1.Dispose();
        ticket1.Dispose(); // double-dispose must be a no-op

        var cancelList = await fixture.ReadClientProtoAsync<CMsgClientAuthList>( server, EMsg.ClientAuthList, ct );
        Assert.Equal( 1u, cancelList.Body.last_request_seq );
        Assert.Equal( 1u, cancelList.Body.last_request_seq_from_server );
        Assert.Equal( 2u, cancelList.Body.message_sequence );
        Assert.Equal( [ appId ], cancelList.Body.app_ids );
        Assert.Empty( cancelList.Body.tickets );

        await fixture.SendAuthListAckAsync( server, messageSequence: 2, [ appId ], [], ct );

        // 2nd session must increment sequence and contain only the new ticket
        var ticket2Task = auth.GetAuthSessionTicket( appId );
        await fixture.HandleOwnershipTicketRequestAsync( server, appId, ct );

        var list2 = await fixture.ReadClientProtoAsync<CMsgClientAuthList>( server, EMsg.ClientAuthList, ct );
        Assert.Equal( 2u, list2.Body.last_request_seq );
        Assert.Equal( 2u, list2.Body.last_request_seq_from_server );
        Assert.Equal( 3u, list2.Body.message_sequence );
        Assert.Equal( 3u, list2.Body.tokens_left );
        var crc2 = Assert.Single( list2.Body.tickets ).ticket_crc;
        Assert.NotEqual( crc1, crc2 );

        await fixture.SendAuthListAckAsync( server, messageSequence: 3, [ appId ], [ crc2 ], ct );
        using var ticket2 = await ticket2Task.WaitAsync( WaitTimeout, ct );

        fixture.Client.Disconnect();
        await fixture.WaitForCallbackAsync<SteamClient.DisconnectedCallback>( ct );
    }

    [Fact]
    public async Task DisconnectClearsTicketsTokensAndSequence()
    {
        const uint appId = 440;
        var ct = TestContext.Current.CancellationToken;

        using var fixture = new Fixture();
        var server1 = await fixture.ConnectAndLogOnAsync( tokenCount: 3, ct );
        var auth = fixture.Client.GetRequiredHandler<SteamAuthTicket>();

        // Acquire a ticket and deliberately do NOT dispose it before disconnecting
        var ticket1Task = auth.GetAuthSessionTicket( appId );
        await fixture.HandleOwnershipTicketRequestAsync( server1, appId, ct );

        var list1 = await fixture.ReadClientProtoAsync<CMsgClientAuthList>( server1, EMsg.ClientAuthList, ct );
        var crc1 = Assert.Single( list1.Body.tickets ).ticket_crc;
        await fixture.SendAuthListAckAsync( server1, messageSequence: 1, [ appId ], [ crc1 ], ct );
        var staleTicket = await ticket1Task.WaitAsync( WaitTimeout, ct );

        fixture.Client.Disconnect();
        await fixture.WaitForCallbackAsync<SteamClient.DisconnectedCallback>( ct );

        // Reconnect on the same SteamClient instance
        var server2 = await fixture.ConnectAndLogOnAsync( tokenCount: 2, ct );

        // Disposing the pre-disconnect ticket after reconnect must be a no-op
        staleTicket.Dispose();

        var ticket2Task = auth.GetAuthSessionTicket( appId );
        await fixture.HandleOwnershipTicketRequestAsync( server2, appId, ct );

        var list2 = await fixture.ReadClientProtoAsync<CMsgClientAuthList>( server2, EMsg.ClientAuthList, ct );
        Assert.Equal( 0u, list2.Body.last_request_seq );
        Assert.Equal( 0u, list2.Body.last_request_seq_from_server );
        Assert.Equal( 1u, list2.Body.message_sequence );
        Assert.Equal( 1u, list2.Body.tokens_left );
        var crc2 = Assert.Single( list2.Body.tickets ).ticket_crc;
        Assert.NotEqual( crc1, crc2 );

        await fixture.SendAuthListAckAsync( server2, messageSequence: 1, [ appId ], [ crc2 ], ct );
        using var ticket2 = await ticket2Task.WaitAsync( WaitTimeout, ct );

        fixture.Client.Disconnect();
        await fixture.WaitForCallbackAsync<SteamClient.DisconnectedCallback>( ct );
    }

    [Fact]
    public async Task TicketAuthCompleteFailurePrunesRejectedTicket()
    {
        const uint appId = 440;
        var ct = TestContext.Current.CancellationToken;

        using var fixture = new Fixture();
        var server = await fixture.ConnectAndLogOnAsync( tokenCount: 3, ct );
        var auth = fixture.Client.GetRequiredHandler<SteamAuthTicket>();

        var ticket1Task = auth.GetAuthSessionTicket( appId );
        await fixture.HandleOwnershipTicketRequestAsync( server, appId, ct );

        var list1 = await fixture.ReadClientProtoAsync<CMsgClientAuthList>( server, EMsg.ClientAuthList, ct );
        var crc1 = Assert.Single( list1.Body.tickets ).ticket_crc;
        await fixture.SendAuthListAckAsync( server, messageSequence: 1, [ appId ], [ crc1 ], ct );
        using var ticket1 = await ticket1Task.WaitAsync( WaitTimeout, ct );

        // Server reports ticket1 rejected with AuthTicketInvalid
        var complete = new ClientMsgProtobuf<CMsgClientTicketAuthComplete>( EMsg.ClientTicketAuthComplete );
        complete.Body.game_id = appId;
        complete.Body.ticket_crc = crc1;
        complete.Body.eauth_session_response = ( uint )EAuthSessionResponse.AuthTicketInvalid;
        await fixture.SendServerMsgAsync( server, complete, ct );

        var cb = await fixture.WaitForCallbackAsync<SteamAuthTicket.TicketAuthCompleteCallback>( ct );
        Assert.Equal( EAuthSessionResponse.AuthTicketInvalid, cb.AuthSessionResponse );

        // Next ticket request must not re-send the rejected crc1
        var ticket2Task = auth.GetAuthSessionTicket( appId );
        await fixture.HandleOwnershipTicketRequestAsync( server, appId, ct );

        var list2 = await fixture.ReadClientProtoAsync<CMsgClientAuthList>( server, EMsg.ClientAuthList, ct );
        var crc2 = Assert.Single( list2.Body.tickets ).ticket_crc;
        Assert.NotEqual( crc1, crc2 );

        await fixture.SendAuthListAckAsync( server, messageSequence: 2, [ appId ], [ crc2 ], ct );
        using var ticket2 = await ticket2Task.WaitAsync( WaitTimeout, ct );

        fixture.Client.Disconnect();
        await fixture.WaitForCallbackAsync<SteamClient.DisconnectedCallback>( ct );
    }

    sealed class Fixture : IDisposable
    {
        readonly LoopbackWebSocketHandler handler = new LoopbackWebSocketHandler();

        public Fixture()
        {
            var configuration = SteamConfiguration.Create( builder => builder
                .WithProtocolTypes( ProtocolTypes.WebSocket )
                .WithHttpClientFactory( purpose => new HttpClient( handler, disposeHandler: false ) ) );

            Client = new SteamClient( configuration );
        }

        public SteamClient Client { get; }

        public async Task<WebSocket> ConnectAndLogOnAsync( int tokenCount, CancellationToken ct )
        {
            Client.Connect( ServerRecord.CreateWebSocketServer( "localhost:1" ) );

            var server = await handler.AcceptServerAsync();
            await WaitForCallbackAsync<SteamClient.ConnectedCallback>( ct );
            Assert.True( Client.IsConnected );

            // Send tokens before ClientLogOnResponse so they are guaranteed to be processed
            // on the ordered WebSocket stream before LoggedOnCallback is observed.
            var tokens = new ClientMsgProtobuf<CMsgClientGameConnectTokens>( EMsg.ClientGameConnectTokens );
            tokens.Body.max_tokens_to_keep = 10;
            for ( byte i = 1; i <= tokenCount; i++ )
            {
                tokens.Body.tokens.Add( [ i, i, i, i, i, i, i, i ] );
            }
            await SendServerMsgAsync( server, tokens, ct );

            var logOnResponse = new ClientMsgProtobuf<CMsgClientLogonResponse>( EMsg.ClientLogOnResponse );
            logOnResponse.Body.eresult = ( int )EResult.OK;
            logOnResponse.Body.cell_id = 1;
            logOnResponse.Body.public_ip = new CMsgIPAddress { v4 = 0x7F000001 };
            logOnResponse.Body.legacy_out_of_game_heartbeat_seconds = 60;
            logOnResponse.ProtoHeader.steamid = new SteamID( 1, EUniverse.Public, EAccountType.Individual );
            logOnResponse.ProtoHeader.client_sessionid = 12345;
            await SendServerMsgAsync( server, logOnResponse, ct );

            var loggedOn = await WaitForCallbackAsync<SteamUser.LoggedOnCallback>( ct );
            Assert.Equal( EResult.OK, loggedOn.Result );

            return server;
        }

        public async Task HandleOwnershipTicketRequestAsync( WebSocket server, uint appId, CancellationToken ct )
        {
            var req = await ReadClientProtoAsync<CMsgClientGetAppOwnershipTicket>( server, EMsg.ClientGetAppOwnershipTicket, ct );
            Assert.Equal( appId, req.Body.app_id );

            var resp = new ClientMsgProtobuf<CMsgClientGetAppOwnershipTicketResponse>( EMsg.ClientGetAppOwnershipTicketResponse );
            resp.TargetJobID = req.SourceJobID;
            resp.Body.eresult = ( uint )EResult.OK;
            resp.Body.app_id = appId;
            resp.Body.ticket = [ 0xAA, 0xBB, 0xCC, 0xDD ];
            await SendServerMsgAsync( server, resp, ct );
        }

        public Task SendAuthListAckAsync( WebSocket server, uint messageSequence, uint[] appIds, uint[] ticketCrcs, CancellationToken ct )
        {
            var ack = new ClientMsgProtobuf<CMsgClientAuthListAck>( EMsg.ClientAuthListAck );
            ack.Body.message_sequence = messageSequence;
            ack.Body.app_ids.AddRange( appIds );
            ack.Body.ticket_crc.AddRange( ticketCrcs );
            return SendServerMsgAsync( server, ack, ct );
        }

        public Task SendServerMsgAsync<T>( WebSocket server, ClientMsgProtobuf<T> msg, CancellationToken ct )
            where T : ProtoBuf.IExtensible, new()
        {
            return server.SendAsync( msg.Serialize(), WebSocketMessageType.Binary, endOfMessage: true, ct );
        }

        public async Task<ClientMsgProtobuf<T>> ReadClientProtoAsync<T>( WebSocket server, EMsg expectedMsg, CancellationToken ct )
            where T : ProtoBuf.IExtensible, new()
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource( ct );
            cts.CancelAfter( WaitTimeout );

            var buffer = new byte[ 16384 ];
            while ( true )
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult res;
                do
                {
                    res = await server.ReceiveAsync( buffer, cts.Token );
                    if ( res.MessageType == WebSocketMessageType.Close )
                    {
                        Assert.Fail( $"WebSocket closed while waiting for {expectedMsg}." );
                    }

                    ms.Write( buffer, 0, res.Count );
                }
                while ( !res.EndOfMessage );

                var raw = ms.ToArray();
                if ( raw.Length < 4 )
                {
                    continue;
                }

                var rawEMsg = BinaryPrimitives.ReadUInt32LittleEndian( raw );
                var emsg = MsgUtil.GetMsg( rawEMsg );
                if ( emsg == expectedMsg )
                {
                    var packet = new PacketClientMsgProtobuf( emsg, raw );
                    return new ClientMsgProtobuf<T>( packet );
                }
            }
        }

        public async Task<T> WaitForCallbackAsync<T>( CancellationToken ct ) where T : CallbackMsg
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource( ct );
            cts.CancelAfter( WaitTimeout );

            try
            {
                while ( true )
                {
                    var callback = await Client.WaitForCallbackAsync( cts.Token );
                    if ( callback is T match )
                    {
                        return match;
                    }
                }
            }
            catch ( OperationCanceledException )
            {
                Assert.Fail( $"{typeof( T ).Name} was not posted in time." );
                return null!;
            }
        }

        public void Dispose()
        {
            handler.Dispose();
        }
    }
}
