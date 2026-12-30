using System;
using System.Collections.Generic;
using System.Threading;

using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Internal; // brings in our protobuf client messages
using SteamKit2.GC; // brings in the GC related classes
using SteamKit2.GC.Dota.Internal; // brings in dota specific protobuf messages

namespace DotaMatchRequest;

class DotaClient
{
    SteamClient client;

    SteamUser user;
    SteamGameCoordinator gameCoordinator;

    CallbackManager callbackMgr;

    string userName;
    string password;

    ulong matchId;

    bool gotMatch;


    public CMsgDOTAMatch Match { get; private set; }


    // dota2's appid
    const int APPID = 570;


    public DotaClient( string userName, string password, ulong matchId )
    {
        this.userName = userName;
        this.password = password;

        this.matchId = matchId;

        client = new SteamClient();

        // get our handlers
        user = client.GetHandler<SteamUser>();
        gameCoordinator = client.GetHandler<SteamGameCoordinator>();

        // setup callbacks
        callbackMgr = new CallbackManager( client );

        callbackMgr.Subscribe<SteamClient.ConnectedCallback>( OnConnected );
        callbackMgr.Subscribe<SteamUser.LoggedOnCallback>( OnLoggedOn );
        callbackMgr.Subscribe<SteamGameCoordinator.MessageCallback>( OnGCMessage );
    }


    public void Connect()
    {
        Console.WriteLine( "Connecting to Steam..." );

        // begin the connection to steam
        client.Connect();
    }

    public void Wait()
    {
        while ( !gotMatch )
        {
            // continue running callbacks until we get match details
            callbackMgr.RunWaitCallbacks( TimeSpan.FromSeconds( 1 ) );
        }
    }


    // called when the client successfully (or unsuccessfully) connects to steam
    async void OnConnected( SteamClient.ConnectedCallback callback )
    {
        Console.WriteLine( "Connected! Logging '{0}' into Steam...", userName );

        // we've successfully connected, so now attempt to logon
        // begin authenticating via credentials, this will ask for a Steam Guard code on the console if the account needs one
        // see 000_Authentication for a detailed explanation of this flow
        var authSession = await client.Authentication.BeginAuthSessionViaCredentialsAsync( new AuthSessionDetails
        {
            Username = userName,
            Password = password,
            Authenticator = new UserConsoleAuthenticator(),
        } );

        var pollResponse = await authSession.PollingWaitForResultAsync();

        // note that the refresh token is what we log on with
        user.LogOn( new SteamUser.LogOnDetails
        {
            Username = pollResponse.AccountName,
            AccessToken = pollResponse.RefreshToken,
        } );
    }

    // called when the client successfully (or unsuccessfully) logs onto an account
    void OnLoggedOn( SteamUser.LoggedOnCallback callback )
    {
        if ( callback.Result != EResult.OK )
        {
            Console.WriteLine( "Unable to logon to Steam: {0}", callback.Result );

            gotMatch = true; // we didn't actually get the match details, but we need to jump out of the callback loop
            return;
        }

        Console.WriteLine( "Logged in! Launching DOTA..." );

        // we've logged into the account
        // now we need to inform the steam server that we're playing dota (in order to receive GC messages)

        // steamkit doesn't expose the "play game" message through any handler, so we'll just send the message manually
        // CMsgClientGamesPlayed is a regular steam message, so SteamKit's own protobuf model can serialize it
        var playGame = new ClientMsgProtobuf<CMsgClientGamesPlayed>( EMsg.ClientGamesPlayed, SteamKitProtobuf.Model );

        playGame.Body.games_played.Add( new CMsgClientGamesPlayed.GamePlayed
        {
            game_id = new GameID( APPID ), // or game_id = APPID,
        } );

        // send it off
        // notice here we're sending this message directly using the SteamClient
        client.Send( playGame );

        // delay a little to give steam some time to establish a GC connection to us
        Thread.Sleep( 5000 );

        // inform the dota GC that we want a session
        // GC messages are serialized with our own protobuf model, see DotaProtobufModel
        var clientHello = new ClientGCMsgProtobuf<SteamKit2.GC.Dota.Internal.CMsgClientHello>( ( uint )EGCBaseClientMsg.k_EMsgGCClientHello, DotaProtobufModel.Instance );
        clientHello.Body.engine = ESourceEngine.k_ESE_Source2;
        gameCoordinator.Send( clientHello, APPID );
    }

    // called when a gamecoordinator (GC) message arrives
    // these kinds of messages are designed to be game-specific
    // in this case, we'll be handling dota's GC messages
    void OnGCMessage( SteamGameCoordinator.MessageCallback callback )
    {
        // setup our dispatch table for messages
        // this makes the code cleaner and easier to maintain
        var messageMap = new Dictionary<uint, Action<IPacketGCMsg>>
            {
                { ( uint )EGCBaseClientMsg.k_EMsgGCClientWelcome, OnClientWelcome },
                { ( uint )EDOTAGCMsg.k_EMsgGCMatchDetailsResponse, OnMatchDetails },
            };

        Action<IPacketGCMsg> func;
        if ( !messageMap.TryGetValue( callback.EMsg, out func ) )
        {
            // this will happen when we receive some GC messages that we're not handling
            // this is okay because we're handling every essential message, and the rest can be ignored
            return;
        }

        func( callback.Message );
    }

    // this message arrives when the GC welcomes a client
    // this happens after telling steam that we launched dota (with the ClientGamesPlayed message)
    // this can also happen after the GC has restarted (due to a crash or new version)
    void OnClientWelcome( IPacketGCMsg packetMsg )
    {
        // in order to get at the contents of the message, we need to create a ClientGCMsgProtobuf from the packet message we receive
        // note here the difference between ClientGCMsgProtobuf and the ClientMsgProtobuf used when sending ClientGamesPlayed
        // this message is used for the GC, while the other is used for general steam messages
        var msg = new ClientGCMsgProtobuf<CMsgClientWelcome>( packetMsg, DotaProtobufModel.Instance );

        Console.WriteLine( "GC is welcoming us. Version: {0}", msg.Body.version );

        Console.WriteLine( "Requesting details of match {0}", matchId );

        // at this point, the GC is now ready to accept messages from us
        // so now we'll request the details of the match we're looking for

        var requestMatch = new ClientGCMsgProtobuf<CMsgGCMatchDetailsRequest>( ( uint )EDOTAGCMsg.k_EMsgGCMatchDetailsRequest, DotaProtobufModel.Instance );
        requestMatch.Body.match_id = matchId;

        gameCoordinator.Send( requestMatch, APPID );
    }

    // this message arrives after we've requested the details for a match
    void OnMatchDetails( IPacketGCMsg packetMsg )
    {
        var msg = new ClientGCMsgProtobuf<CMsgGCMatchDetailsResponse>( packetMsg, DotaProtobufModel.Instance );

        EResult result = ( EResult )msg.Body.result;
        if ( result != EResult.OK )
        {
            Console.WriteLine( "Unable to request match details: {0}", result );
        }

        gotMatch = true;
        Match = msg.Body.match;

        // we've got everything we need, we can disconnect from steam now
        client.Disconnect();
    }
}
