// AmpBridge.cs - glue between Ultima Memento and the CubeCoders AMP panel.
//
// Installed to World/Info/Scripts/AMP/ by the AMP template every time the server starts
// (only rewritten when it changes). Do not edit it there; your changes would be replaced.
//
// What it does:
//  * Reads commands that AMP sends to the console (save, shutdown, broadcast, online, help)
//    and runs them on the game thread. AMP stops the server with "shutdown", which saves
//    the world first. Not used when S_EnableConsole is on: the built-in console then
//    handles the same "save" and "shutdown" commands.
//  * Prints "[AMP] ..." lines that AMP uses to detect when the server is ready and when
//    players join or leave.
//  * Sets the owner account password chosen in AMP (if any).
//  * Corrects the game server address in the shard list ("LAN Address" and "Address Rules"
//    in AMP). After login the UO client reconnects to that address; inside a Docker
//    container the stock ServerList would send players on your network the container's
//    internal address, which they cannot reach.
//  * After a crash, exits instead of starting a second copy of the server that AMP cannot
//    see or stop. CrashGuard still writes its crash report and backup; AMP restarts the
//    server if its "restart on crash" option is on.
//  * Replaces [Restart with a message: a restarted process would run outside AMP.
//
// IMPORTANT: this file is embedded in an AMP CreateFile stage. AMP replaces double curly
// brace placeholders in that text, so it must never contain two opening or two closing
// curly braces next to each other. tools/build.py checks this. Keep it C# 5 compatible.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using Server;
using Server.Accounting;
using Server.Commands;
using Server.Network;

namespace Server.Misc
{
	public static class AmpBridgeAccounts
	{
		// Runs before the other Initialize methods (accounts are loaded by then), so the
		// owner account exists before anything checks for it.
		[CallPriority( -1000000 )]
		public static void Initialize()
		{
			try
			{
				AmpBridge.LoadRuntimeSettings();
				AmpBridge.ApplyOwnerAccount();
			}
			catch ( Exception ex )
			{
				Console.WriteLine( "[AMP] Could not apply the owner account settings: {0}", ex.Message );
			}
		}
	}

	public static class AmpBridge
	{
		private static bool m_ShuttingDown;

		// Runs after every other Initialize method so the [Restart registration wins.
		[CallPriority( 1000000 )]
		public static void Initialize()
		{
			EventSink.ServerStarted += new ServerStartedEventHandler( OnServerStarted );
			EventSink.Login += new LoginEventHandler( OnLogin );
			EventSink.Logout += new LogoutEventHandler( OnLogout );
			EventSink.Crashed += new CrashedEventHandler( OnCrashed );

			DisableDetachedCrashRestart();

			try
			{
				LoadRuntimeSettings();
				SetupShardAddresses();
			}
			catch ( Exception ex )
			{
				Console.WriteLine( "[AMP] Could not apply the LAN Address / Address Rules settings: {0}", ex.Message );
			}

			CommandSystem.Register( "Restart", AccessLevel.Administrator, new CommandEventHandler( Restart_OnCommand ) );

			if ( !MySettings.S_EnableConsole )
			{
				Thread reader = new Thread( new ThreadStart( ReadConsole ) );
				reader.IsBackground = true;
				reader.Name = "AMP console reader";
				reader.Start();
			}
		}

		// ---------------------------------------------------------------- runtime settings

		private static Dictionary<string, string> m_Runtime;
		private static bool m_RuntimeFound;

		// AMP writes amp/runtime.kvp before every start (owner account, LAN Address, Address
		// Rules). It is read once and deleted, because it can contain the owner password.
		public static void LoadRuntimeSettings()
		{
			if ( m_Runtime != null )
				return;

			m_Runtime = new Dictionary<string, string>();
			string path = Path.Combine( Path.Combine( Path.Combine( Core.BaseDirectory, ".." ), "amp" ), "runtime.kvp" );

			if ( !File.Exists( path ) )
				return;

			m_RuntimeFound = true;

			foreach ( string raw in File.ReadAllLines( path ) )
			{
				string line = raw.TrimEnd( '\r' );
				int eq = line.IndexOf( '=' );

				if ( eq > 0 )
					m_Runtime[line.Substring( 0, eq ).Trim()] = line.Substring( eq + 1 );
			}

			try
			{
				File.Delete( path ); // do not leave the password lying around on disk
			}
			catch
			{
			}
		}

		private static string RuntimeValue( string key )
		{
			string value;

			if ( m_Runtime == null || !m_Runtime.TryGetValue( key, out value ) )
				return "";

			if ( value.StartsWith( "{" + "{" ) ) // AMP did not fill in this setting
				return "";

			return value;
		}

		// ---------------------------------------------------------------- owner account

		public static void ApplyOwnerAccount()
		{
			if ( !m_RuntimeFound )
				return;

			string user = RuntimeValue( "OwnerUsername" ).Trim();
			string pass = RuntimeValue( "OwnerPassword" );

			if ( user.Length == 0 )
				user = "Admin";

			if ( pass.Length == 0 )
			{
				Account existing = Accounts.GetAccount( user ) as Account;

				if ( existing != null && existing.CheckPassword( "password" ) )
				{
					Console.WriteLine( "[AMP] WARNING: account '{0}' still has the default password 'password'.", user );
					Console.WriteLine( "[AMP] WARNING: set 'Owner account password' in AMP before other people can connect." );
				}

				return;
			}

			Account acct = Accounts.GetAccount( user ) as Account;

			if ( acct == null )
			{
				acct = new Account( user, pass );
				acct.AccessLevel = AccessLevel.Owner;
				Console.WriteLine( "[AMP] Created owner account '{0}'.", user );
				return;
			}

			if ( !acct.CheckPassword( pass ) )
			{
				acct.SetPassword( pass );
				Console.WriteLine( "[AMP] Updated the password of account '{0}'.", user );
			}

			if ( acct.AccessLevel < AccessLevel.Owner )
			{
				acct.AccessLevel = AccessLevel.Owner;
				Console.WriteLine( "[AMP] Account '{0}' now has Owner access.", user );
			}
		}

		// ---------------------------------------------------------------- shard list address
		//
		// After login the UO client disconnects and reconnects to the game server at the address
		// in the shard list. The stock ServerList sends a player who connects from a private
		// address the server's own address. Inside a Docker container that is the container's
		// internal address (172.17.x.x), which only the host can reach, so players on the LAN
		// time out right after picking the shard. Players from the internet get the public
		// address (S_Address or the auto-detected one), which still works.
		//
		// This handler runs after the stock one and replaces the address:
		//  1. the first Address Rule whose client network contains the player's address;
		//  2. otherwise LAN Address, for a player on a private network (not loopback).
		// The port is kept.

		private sealed class AddressRule
		{
			public string Network;
			public bool Everyone;
			public uint Prefix;
			public uint Mask;
			public IPAddress Target;

			public bool Matches( IPAddress client )
			{
				if ( Everyone )
					return true;

				uint value;
				return ToUInt( client, out value ) && ( value & Mask ) == Prefix;
			}
		}

		private static IPAddress m_LanAddress;
		private static List<AddressRule> m_AddressRules = new List<AddressRule>();
		private static bool m_InContainer;
		private static bool m_WarnedInternalAddress;

		private static void SetupShardAddresses()
		{
			m_InContainer = File.Exists( "/.dockerenv" ) || File.Exists( "/run/.containerenv" );

			string lan = RuntimeValue( "LanAddress" ).Trim();

			if ( lan.Length > 0 )
			{
				m_LanAddress = ResolveIPv4( lan );

				if ( m_LanAddress == null )
					Console.WriteLine( "[AMP] WARNING: LAN Address '{0}' is not an IPv4 address or a host name that resolves to one. It is ignored.", lan );
				else
					Console.WriteLine( "[AMP] Players on your network will be sent to {0}.", m_LanAddress );
			}

			foreach ( string part in RuntimeValue( "AddressRules" ).Split( ',', ';' ) )
			{
				string entry = part.Trim();

				if ( entry.Length == 0 )
					continue;

				AddressRule rule = ParseRule( entry );

				if ( rule == null )
				{
					Console.WriteLine( "[AMP] WARNING: Address rule '{0}' is not valid and is ignored. Write it as client-network=address, for example 100.64.0.0/10=100.80.1.2.", entry );
					continue;
				}

				m_AddressRules.Add( rule );
				Console.WriteLine( "[AMP] Address rule: players from {0} will be sent to {1}.", rule.Network, rule.Target );
			}

			EventSink.ServerList += new ServerListEventHandler( OnServerList );
		}

		private static AddressRule ParseRule( string entry )
		{
			int eq = entry.IndexOf( '=' );

			if ( eq <= 0 )
				return null;

			string network = entry.Substring( 0, eq ).Trim();
			AddressRule rule = new AddressRule();
			rule.Network = network;
			rule.Target = ResolveIPv4( entry.Substring( eq + 1 ).Trim() );

			if ( rule.Target == null )
				return null;

			if ( network == "*" )
			{
				rule.Everyone = true;
				return rule;
			}

			int bits = 32;
			int slash = network.IndexOf( '/' );

			if ( slash >= 0 )
			{
				if ( !int.TryParse( network.Substring( slash + 1 ), out bits ) || bits < 0 || bits > 32 )
					return null;

				network = network.Substring( 0, slash );
			}

			IPAddress ip;
			uint value;

			if ( !IPAddress.TryParse( network, out ip ) || !ToUInt( ip, out value ) )
				return null;

			rule.Mask = bits == 0 ? 0u : uint.MaxValue << ( 32 - bits );
			rule.Prefix = value & rule.Mask;
			return rule;
		}

		private static void OnServerList( ServerListEventArgs e )
		{
			try
			{
				if ( e.Rejected || e.Servers.Count == 0 )
					return;

				Socket socket = e.State.Socket;
				IPAddress client = Normalize( ( (IPEndPoint)socket.RemoteEndPoint ).Address );
				IPAddress local = Normalize( ( (IPEndPoint)socket.LocalEndPoint ).Address );
				IPAddress target = null;

				for ( int i = 0; i < m_AddressRules.Count && target == null; i++ )
				{
					if ( m_AddressRules[i].Matches( client ) )
						target = m_AddressRules[i].Target;
				}

				if ( target == null && m_LanAddress != null && IsPrivate( client ) )
					target = m_LanAddress;

				foreach ( ServerInfo info in e.Servers )
				{
					if ( target != null )
					{
						info.Address = new IPEndPoint( target, info.Address.Port );
					}
					else if ( m_InContainer && !m_WarnedInternalAddress && Normalize( info.Address.Address ).Equals( local ) && !SameSlash16( client, local ) )
					{
						// The only machine that can reach the container's own address is the host.
						m_WarnedInternalAddress = true;
						Console.WriteLine( "[AMP] WARNING: {0} was sent to {1}, the container's internal address, so their client will time out after picking the shard.", client, info.Address.Address );
						Console.WriteLine( "[AMP] WARNING: set 'LAN Address' (players on your network) or 'Public Address' (players on the internet) under Memento Server > Server Options." );
					}
				}

				Console.WriteLine( "[AMP] Login from {0}: the shard list sends them to {1}.", client, e.Servers[0].Address );
			}
			catch ( Exception ex )
			{
				Console.WriteLine( "[AMP] Could not adjust the shard list address: {0}", ex.Message );
			}
		}

		private static IPAddress ResolveIPv4( string text )
		{
			IPAddress ip;

			if ( IPAddress.TryParse( text, out ip ) )
			{
				ip = Normalize( ip );
				return ip.AddressFamily == AddressFamily.InterNetwork ? ip : null;
			}

			try
			{
				foreach ( IPAddress candidate in Dns.GetHostAddresses( text ) )
				{
					if ( candidate.AddressFamily == AddressFamily.InterNetwork )
						return candidate;
				}
			}
			catch
			{
			}

			return null;
		}

		private static IPAddress Normalize( IPAddress ip )
		{
			if ( ip != null && ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.IsIPv4MappedToIPv6 )
				return ip.MapToIPv4();

			return ip;
		}

		private static bool ToUInt( IPAddress ip, out uint value )
		{
			value = 0;
			ip = Normalize( ip );

			if ( ip == null || ip.AddressFamily != AddressFamily.InterNetwork )
				return false;

			byte[] b = ip.GetAddressBytes();
			value = ( (uint)b[0] << 24 ) | ( (uint)b[1] << 16 ) | ( (uint)b[2] << 8 ) | b[3];
			return true;
		}

		// Same private ranges as the stock ServerList, without loopback: a client on the
		// server machine itself keeps being sent to loopback.
		private static bool IsPrivate( IPAddress ip )
		{
			uint v;

			if ( !ToUInt( ip, out v ) )
				return false;

			return ( v & 0xFF000000u ) == 0x0A000000u      // 10.0.0.0/8
				|| ( v & 0xFFF00000u ) == 0xAC100000u      // 172.16.0.0/12
				|| ( v & 0xFFFF0000u ) == 0xC0A80000u      // 192.168.0.0/16
				|| ( v & 0xFFFF0000u ) == 0xA9FE0000u;     // 169.254.0.0/16
		}

		// The Docker host reaches the container from the same /16 (the bridge gateway).
		private static bool SameSlash16( IPAddress a, IPAddress b )
		{
			uint x, y;
			return ToUInt( a, out x ) && ToUInt( b, out y ) && ( x >> 16 ) == ( y >> 16 );
		}

		// ---------------------------------------------------------------- status lines for AMP

		private static void OnServerStarted()
		{
			Console.WriteLine( "[AMP] Server started. Listening on port {0}.", MySettings.S_Port );
		}

		private static void OnLogin( LoginEventArgs e )
		{
			Mobile m = e.Mobile;

			if ( m == null || m.Player == false )
				return;

			Console.WriteLine( "[AMP] Player joined: {0} ({1})", m.Name, DescribeAccount( m ) );
		}

		private static void OnLogout( LogoutEventArgs e )
		{
			Mobile m = e.Mobile;

			if ( m == null || m.Player == false )
				return;

			Console.WriteLine( "[AMP] Player left: {0} ({1})", m.Name, DescribeAccount( m ) );
		}

		private static string DescribeAccount( Mobile m )
		{
			string account = m.Account == null ? "?" : m.Account.Username;
			return "account " + account + ", serial 0x" + m.Serial.Value.ToString( "X" );
		}

		// ---------------------------------------------------------------- crashes and restarts

		private static void DisableDetachedCrashRestart()
		{
			try
			{
				Type crashGuard = Type.GetType( "Server.Misc.CrashGuard" );

				if ( crashGuard == null )
					return;

				FieldInfo restart = crashGuard.GetField( "RestartServer", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public );

				if ( restart != null && restart.FieldType == typeof( bool ) && !restart.IsLiteral && !restart.IsInitOnly )
					restart.SetValue( null, false );
			}
			catch
			{
			}
		}

		private static void OnCrashed( CrashedEventArgs e )
		{
			e.Close = true; // exit instead of waiting for a key press
			Console.WriteLine( "[AMP] The server crashed and will now exit. The report is in World/Crash <date>.log and a copy of the saves is in World/Backups/Crashed." );
		}

		private static void Restart_OnCommand( CommandEventArgs e )
		{
			e.Mobile.SendMessage( "This server is managed by AMP. Use the Restart button in the AMP panel instead." );
		}

		// ---------------------------------------------------------------- console commands

		private static void ReadConsole()
		{
			while ( true )
			{
				string line;

				try
				{
					line = Console.ReadLine();
				}
				catch
				{
					return;
				}

				if ( line == null )
					return; // stdin closed

				line = line.Trim();

				if ( line.Length > 0 )
					Timer.DelayCall( TimeSpan.Zero, new TimerStateCallback( Execute ), line );
			}
		}

		private static void Execute( object state )
		{
			string line = (string)state;
			string command = line;
			string rest = "";
			int space = line.IndexOf( ' ' );

			if ( space > 0 )
			{
				command = line.Substring( 0, space );
				rest = line.Substring( space + 1 ).Trim();
			}

			try
			{
				switch ( command.ToLowerInvariant() )
				{
					case "save":
						Console.WriteLine( "[AMP] Saving the world..." );
						AutoSave.Save();
						break;

					case "shutdown":
					case "stop":
						Shutdown( rest.ToLowerInvariant() != "nosave" );
						break;

					case "broadcast":
					case "bc":
						if ( rest.Length == 0 )
						{
							Console.WriteLine( "[AMP] Usage: broadcast <message>" );
							break;
						}

						World.Broadcast( 0x35, true, rest );
						Console.WriteLine( "[AMP] Broadcast sent." );
						break;

					case "online":
					case "players":
						ListOnline();
						break;

					case "help":
					case "?":
						Console.WriteLine( "[AMP] Console commands:" );
						Console.WriteLine( "[AMP]   save                save the world now" );
						Console.WriteLine( "[AMP]   shutdown            save the world, then stop the server" );
						Console.WriteLine( "[AMP]   shutdown nosave     stop the server without saving" );
						Console.WriteLine( "[AMP]   broadcast <text>    message every online player" );
						Console.WriteLine( "[AMP]   online              list online players" );
						break;

					default:
						Console.WriteLine( "[AMP] Unknown command '{0}'. Type 'help' for the list.", command );
						break;
				}
			}
			catch ( Exception ex )
			{
				Console.WriteLine( "[AMP] Command '{0}' failed: {1}", command, ex.Message );
			}
		}

		private static void Shutdown( bool save )
		{
			if ( m_ShuttingDown )
				return;

			m_ShuttingDown = true;

			if ( save )
			{
				Console.WriteLine( "[AMP] Saving the world before shutting down..." );
				World.Broadcast( 0x35, true, "The server is shutting down. The world is being saved." );
				AutoSave.Save();
			}

			Console.WriteLine( "[AMP] Shutting down." );
			Core.Kill( false );
		}

		private static void ListOnline()
		{
			List<NetState> states = NetState.Instances;
			int count = 0;

			for ( int i = 0; i < states.Count; i++ )
			{
				Mobile m = states[i].Mobile;

				if ( m == null )
					continue;

				count++;
				Console.WriteLine( "[AMP]   {0} ({1}) from {2}", m.Name, DescribeAccount( m ), states[i] );
			}

			Console.WriteLine( "[AMP] {0} player(s) online.", count );
		}
	}
}
