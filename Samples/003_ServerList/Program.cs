using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Discovery;
using System;
using System.IO;

//
// Sample 003: ServerList
//
// this sample will give an example of how the server list can be used to
// optimize your chance of a successful connection.

if ( args.Length < 2 )
{
    Console.WriteLine( "Sample 003: No username and password specified!" );
    return;
}

// save our logon details
var user = args[ 0 ];
var pass = args[ 1 ];

var cellid = 0u;

// if we've previously connected and saved our cellid, load it.
if ( File.Exists( "cellid.txt" ) )
{
    if ( !uint.TryParse( File.ReadAllText( "cellid.txt"), out cellid ) )
    {
        Console.WriteLine( "Error parsing cellid from cellid.txt. Continuing with cellid 0." );
        cellid = 0;
    }
    else
    {
        Console.WriteLine( $"Using persisted cell ID {cellid}" );
    }
}

var configuration = SteamConfiguration.Create( b =>
    b.WithCellID( cellid )
        .WithServerListProvider( new FileStorageServerListProvider("servers_list.bin") ) );

// create our steamclient instance
var steamClient = new SteamClient( configuration );
// create the callback manager which will route callbacks to function calls
var manager = new CallbackManager( steamClient );

// get the steamuser handler, which is used for logging on after successfully connecting
var steamUser = steamClient.GetHandler<SteamUser>();

// register a few callbacks we're interested in
// these are registered upon creation to a callback manager, which will then route the callbacks
// to the functions specified
manager.Subscribe<SteamClient.ConnectedCallback>( OnConnected );
manager.Subscribe<SteamClient.DisconnectedCallback>( OnDisconnected );

manager.Subscribe<SteamUser.LoggedOnCallback>( OnLoggedOn );
manager.Subscribe<SteamUser.LoggedOffCallback>( OnLoggedOff );

Console.CancelKeyPress += ( s, e ) =>
{
    e.Cancel = true;

    Console.WriteLine( "Received {0}, disconnecting...", e.SpecialKey );
    steamUser.LogOff();
};

var isRunning = true;

Console.WriteLine( "Connecting to Steam..." );

// initiate the connection
steamClient.Connect();

// create our callback handling loop
while ( isRunning )
{
    // in order for the callbacks to get routed, they need to be handled by the manager
    manager.RunWaitCallbacks( TimeSpan.FromSeconds( 1 ) );
}

async void OnConnected( SteamClient.ConnectedCallback callback )
{
    Console.WriteLine( "Connected to Steam! Logging in '{0}'...", user );

    // begin authenticating via credentials, this will ask for a Steam Guard code on the console if the account needs one
    // see 000_Authentication for a detailed explanation of this flow
    var authSession = await steamClient.Authentication.BeginAuthSessionViaCredentialsAsync( new AuthSessionDetails
    {
        Username = user,
        Password = pass,
        Authenticator = new UserConsoleAuthenticator(),
    } );

    var pollResponse = await authSession.PollingWaitForResultAsync();

    // note that the refresh token is what we log on with
    steamUser.LogOn( new SteamUser.LogOnDetails
    {
        Username = pollResponse.AccountName,
        AccessToken = pollResponse.RefreshToken,
    } );
}

void OnDisconnected( SteamClient.DisconnectedCallback callback )
{
    Console.WriteLine( "Disconnected from Steam" );

    isRunning = false;
}

void OnLoggedOn( SteamUser.LoggedOnCallback callback )
{
    if ( callback.Result != EResult.OK )
    {
        Console.WriteLine( "Unable to logon to Steam: {0} / {1}", callback.Result, callback.ExtendedResult );

        isRunning = false;
        return;
    }

    // save the current cellid somewhere. if we lose our saved server list, we can use this when retrieving
    // servers from the Steam Directory.
    File.WriteAllText( "cellid.txt", callback.CellID.ToString() );

    Console.WriteLine( "Successfully logged on! Press Ctrl+C to log off..." );
}

static void OnLoggedOff( SteamUser.LoggedOffCallback callback )
{
    Console.WriteLine( "Logged off of Steam: {0}", callback.Result );
}
