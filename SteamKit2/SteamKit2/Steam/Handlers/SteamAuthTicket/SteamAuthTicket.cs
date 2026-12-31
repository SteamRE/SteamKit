using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.IO.Hashing;
using SteamKit2.Internal;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Collections.Concurrent;

namespace SteamKit2
{
    /// <summary>
    /// This handler generates auth session ticket and handles its verification by steam.
    /// </summary>
    public sealed partial class SteamAuthTicket : ClientMsgHandler
    {
        /// <summary>
        /// Represents the information about the generated authentication session ticket.
        /// </summary>
        public enum TicketType : uint
        {
            /// <summary>
            /// Default auth session ticket type.
            /// </summary>
            AuthSession = 2,

            /// <summary>
            /// Web API auth session ticket type.
            /// </summary>
            WebApiTicket = 5
        }

        //According to https://partner.steamgames.com/doc/api/ISteamUser#GetTicketForWebApiResponse_t the m_rgubTicket size is 2560 bytes
        private const int WebApiTicketSize = 2560;

        private readonly Dictionary<EMsg, Action<IPacketMsg>> DispatchMap;
        private readonly Queue<byte[]> GameConnectTokens = new();
        private readonly Dictionary<uint, List<CMsgAuthTicket>> TicketsByGame = [];
        private readonly Lock TicketChangeLock = new();
        private static uint Sequence;
        private uint MessageSequence;
        private uint LastMessageSequenceFromServer;

        // Per-CRC acknowledgement waiters correlated on CMsgClientAuthListAck.ticket_crc
        // rather than TargetJobID (see #1567 / #1663).
        private readonly ConcurrentDictionary<uint, TaskCompletionSource<bool>> TicketAcks = new();
        private static readonly TimeSpan TicketAckTimeout = TimeSpan.FromSeconds( 10 );

        /// <summary>
        /// Initializes all necessary callbacks.
        /// </summary>
        public SteamAuthTicket()
        {
            DispatchMap = new Dictionary<EMsg, Action<IPacketMsg>>
            {
                { EMsg.ClientAuthListAck, HandleTicketAcknowledged },
                { EMsg.ClientTicketAuthComplete, HandleTicketAuthComplete },
                { EMsg.ClientGameConnectTokens, HandleGameConnectTokens },
                { EMsg.ClientLoggedOff, HandleLogOffResponse }
            };
        }

        /// <summary>
        /// Performs <see href="https://partner.steamgames.com/doc/api/ISteamUser#GetAuthSessionTicket">session ticket</see> generation and validation for specified <paramref name="appid"/>. 
        /// </summary>
        /// <param name="appid">Game to generate ticket for.</param>
        /// <returns>A task representing the asynchronous operation. The task result contains a <see cref="TicketInfo"/> 
        /// object that provides details about the generated valid authentication session ticket.</returns>
        public Task<TicketInfo> GetAuthSessionTicket( uint appid )
        {
            return GetAuthSessionTicketInternal( appid, TicketType.AuthSession, string.Empty );
        }

        /// <summary>
        /// Performs <see href="https://partner.steamgames.com/doc/api/ISteamUser#GetAuthTicketForWebApi">WebApi session ticket</see> generation and validation for specified <paramref name="appid"/> and  <paramref name="identity"/> .
        /// </summary>
        /// <param name="appid">Game to generate ticket for.</param>
        /// <param name="identity">The identity of the remote service that will authenticate the ticket. The service should provide a string identifier.</param>
        /// <returns>A task representing the asynchronous operation. The task result contains a <see cref="TicketInfo"/> 
        /// object that provides details about the generated valid authentication WebApi session ticket.</returns>
        public Task<TicketInfo> GetAuthTicketForWebApi( uint appid, string identity )
        {
            return GetAuthSessionTicketInternal( appid, TicketType.WebApiTicket, identity );
        }

        internal async Task<TicketInfo> GetAuthSessionTicketInternal( uint appid, TicketType ticketType, string? identity )
        {
            if ( Client.CellID == null ) throw new Exception( "User not logged in." );

            var apps = Client.GetHandler<SteamApps>() ?? throw new Exception( "Steam Apps instance was null." );
            var appTicket = await apps.GetAppOwnershipTicket( appid );

            if ( appTicket.Result != EResult.OK ) throw new Exception( $"Failed to obtain app ownership ticket. Result: {appTicket.Result}. The user may not own the game or there was an error." );

            byte[]? token;
            lock ( TicketChangeLock )
            {
                GameConnectTokens.TryDequeue( out token );
            }

            if ( token != null )
            {
                var authTicket = BuildAuthTicket( token, ticketType );

                // Steam add the 'str:' prefix to the identity string itself and appends a null terminator
                var serverSecret = string.IsNullOrEmpty( identity )
                    ? null
                    : Encoding.UTF8.GetBytes( $"str:{identity}\0" );
                var crc = RegisterAndSendTicket( appid, authTicket, serverSecret );

                if ( !await WaitForTicketAck( crc ).ConfigureAwait( false ) )
                {
                    DebugLog.WriteLine( nameof( SteamAuthTicket ), $"Ticket CRC {crc} for app {appid} was not acknowledged by Steam within {TicketAckTimeout.TotalSeconds}s; returning it anyway." );
                }

                var tok = CombineTickets( authTicket, appTicket.Ticket, ticketType is TicketType.WebApiTicket );
                return new TicketInfo( this, appid, tok, crc );
            }
            else
            {
                throw new Exception( "There's no available game connect tokens left." );
            }
        }

        internal void CancelAuthTicket( TicketInfo authTicket )
        {
            bool removed;
            lock ( TicketChangeLock )
            {
                if ( !TicketsByGame.TryGetValue( authTicket.AppID, out var tickets ) )
                {
                    return;
                }

                removed = tickets.RemoveAll( x => x.ticket_crc == authTicket.TicketCRC ) > 0;
                if ( tickets.Count == 0 )
                {
                    TicketsByGame.Remove( authTicket.AppID );
                }
            }

            if ( removed )
            {
                SendTickets( forceAppId: authTicket.AppID );
            }
        }

        internal void ClearState()
        {
            lock ( TicketChangeLock )
            {
                GameConnectTokens.Clear();
                TicketsByGame.Clear();
                MessageSequence = 0;
                LastMessageSequenceFromServer = 0;
            }

            foreach ( var (crc, _) in TicketAcks )
            {
                if ( TicketAcks.TryRemove( crc, out var tcs ) )
                {
                    tcs.TrySetResult( false );
                }
            }
        }

        private static byte[] CombineTickets( byte[] authTicket, byte[] appTicket, bool padToWebApiSize )
        {
            var len = appTicket.Length;

            int rawSize = authTicket.Length + 4 + appTicket.Length;
            int target  = padToWebApiSize ? Math.Max(rawSize, WebApiTicketSize) : rawSize;
            
            var token = new byte[ target ];
            var mem = token.AsSpan();
            authTicket.CopyTo( mem );
            MemoryMarshal.Write( mem[ authTicket.Length.. ], in len );
            appTicket.CopyTo( mem[ ( authTicket.Length + 4 ).. ] );

            // The WebApiTicket is always 2560 bytes long, but everything after the tickets is just a trash after memory allocation
            if (padToWebApiSize && rawSize < target)
                RandomNumberGenerator.Fill(mem[rawSize..target]);

            return token;
        }

        /// <summary>
        /// Handles generation of auth ticket.
        /// </summary>
        private static byte[] BuildAuthTicket( byte[] gameConnectToken, TicketType ticketType )
        {
            const int sessionSize =
                4 + // unknown, always 1
                4 + // TicketType, 2 or 5
                4 + // public IP v4, optional
                4 + // private IP v4, optional
                4 + // timestamp & uint.MaxValue
                4;  // sequence

            using var stream = new MemoryStream( gameConnectToken.Length + 4 + sessionSize );
            using ( var writer = new BinaryWriter( stream ) )
            {
                writer.Write( gameConnectToken.Length );
                writer.Write( gameConnectToken );

                writer.Write( sessionSize );
                writer.Write( 1 );
                writer.Write( ( uint )ticketType );

                Span<byte> randomBytes = stackalloc byte[ 8 ];
                RandomNumberGenerator.Fill( randomBytes );
                writer.Write( randomBytes );
                writer.Write( ( uint )Stopwatch.GetTimestamp() );
                // Use Interlocked to safely increment the sequence number
                writer.Write( Interlocked.Increment( ref Sequence ) );
            }
            return stream.ToArray();
        }

        private uint RegisterAndSendTicket( uint appid, byte[] authToken, byte[]? serverSecret )
        {
            uint crc = Crc32.HashToUInt32( authToken );
            lock ( TicketChangeLock )
            {
                if ( !TicketsByGame.TryGetValue( appid, out var items ) )
                {
                    items = [];
                    TicketsByGame[ appid ] = items;
                }

                // Add ticket to specified games list
                items.Add( new CMsgAuthTicket
                {
                    gameid = appid,
                    ticket = authToken,
                    ticket_crc = crc,
                    server_secret = serverSecret
                } );
            }

            // Register the per-CRC ack waiter BEFORE sending, to avoid racing the incoming ack.
            TicketAcks[ crc ] = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );
            SendTickets();
            return crc;
        }

        private async Task<bool> WaitForTicketAck( uint crc )
        {
            if ( !TicketAcks.TryGetValue( crc, out var tcs ) )
            {
                return false;
            }

            try
            {
                var completed = await Task.WhenAny( tcs.Task, Task.Delay( TicketAckTimeout ) ).ConfigureAwait( false );
                return ( completed == tcs.Task ) && tcs.Task.Result;
            }
            finally
            {
                TicketAcks.TryRemove( crc, out _ );
            }
        }
        private void SendTickets( uint? forceAppId = null )
        {
            var auth = new ClientMsgProtobuf<CMsgClientAuthList>( EMsg.ClientAuthList, SteamKitProtobuf.Model );

            lock ( TicketChangeLock )
            {
                var prevSeq = Math.Max( MessageSequence, LastMessageSequenceFromServer );
                MessageSequence = prevSeq + 1;

                auth.Body.tokens_left = ( uint )GameConnectTokens.Count;
                auth.Body.last_request_seq = prevSeq;
                auth.Body.last_request_seq_from_server = LastMessageSequenceFromServer;
                auth.Body.message_sequence = MessageSequence;

                foreach ( var (appId, tickets) in TicketsByGame )
                {
                    auth.Body.app_ids.Add( appId );
                    auth.Body.tickets.AddRange( tickets );
                }

                if ( forceAppId is > 0 && !TicketsByGame.ContainsKey( forceAppId.Value ) )
                {
                    auth.Body.app_ids.Add( forceAppId.Value );
                }
            }

            auth.SourceJobID = Client.GetNextJobID();
            Client.Send( auth );
        }

        /// <summary>
        /// Handles a client message. This should not be called directly.
        /// </summary>
        /// <param name="packetMsg">The packet message that contains the data.</param>
        public override void HandleMsg( IPacketMsg packetMsg )
        {
            ArgumentNullException.ThrowIfNull( packetMsg );

            if ( DispatchMap.TryGetValue( packetMsg.MsgType, out var handlerFunc ) )
            {
                handlerFunc( packetMsg );
            }
        }

        #region ClientMsg Handlers
        private void HandleLogOffResponse( IPacketMsg packetMsg )
        {
            ClearState();
        }
        private void HandleGameConnectTokens( IPacketMsg packetMsg )
        {
            var body = new ClientMsgProtobuf<CMsgClientGameConnectTokens>( packetMsg, SteamKitProtobuf.Model ).Body;

            lock ( TicketChangeLock )
            {
                // Add tokens
                foreach ( var tok in body.tokens )
                {
                    GameConnectTokens.Enqueue( tok );
                }

                // Keep only required amount, discard old entries
                while ( GameConnectTokens.Count > body.max_tokens_to_keep )
                {
                    GameConnectTokens.TryDequeue( out _ );
                }
            }
        }
        private void HandleTicketAuthComplete( IPacketMsg packetMsg )
        {
            // Ticket successfully used to authorize user
            var complete = new ClientMsgProtobuf<CMsgClientTicketAuthComplete>( packetMsg, SteamKitProtobuf.Model );

            if ( complete.Body.eauth_session_response != ( uint )EAuthSessionResponse.OK )
            {
                var appId = new GameID( complete.Body.game_id ).AppID;
                lock ( TicketChangeLock )
                {
                    if ( TicketsByGame.TryGetValue( appId, out var tickets ) )
                    {
                        tickets.RemoveAll( x => x.ticket_crc == complete.Body.ticket_crc );
                        if ( tickets.Count == 0 )
                        {
                            TicketsByGame.Remove( appId );
                        }
                    }
                }
            }

            var inUse = new TicketAuthCompleteCallback( complete.TargetJobID, complete.Body );
            Client.PostCallback( inUse );
        }
        private void HandleTicketAcknowledged( IPacketMsg packetMsg )
        {
            // Ticket acknowledged as valid by Steam
            var authAck = new ClientMsgProtobuf<CMsgClientAuthListAck>( packetMsg, SteamKitProtobuf.Model );

            lock ( TicketChangeLock )
            {
                if ( authAck.Body.message_sequence > LastMessageSequenceFromServer )
                {
                    LastMessageSequenceFromServer = authAck.Body.message_sequence;
                }
            }

            foreach ( var crc in authAck.Body.ticket_crc )
            {
                if ( TicketAcks.TryGetValue( crc, out var tcs ) )
                {
                    tcs.TrySetResult( true );
                }
            }

            var acknowledged = new TicketAcceptedCallback( authAck.TargetJobID, authAck.Body );
            Client.PostCallback( acknowledged );
        }
        #endregion
    }
}
