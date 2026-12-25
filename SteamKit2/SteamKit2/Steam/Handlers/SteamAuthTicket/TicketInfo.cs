using System;
using System.Threading;

namespace SteamKit2
{
    public sealed partial class SteamAuthTicket
    {
        /// <summary>
        /// Represents a valid authorized session ticket.
        /// </summary>
        public class TicketInfo : IDisposable
        {
            /// <summary>
            /// Application the ticket was generated for.
            /// </summary>
            internal uint AppID { get; }
            /// <summary>
            /// Bytes of the valid Session Ticket
            /// </summary>
            public byte[] Ticket { get; }
            internal uint TicketCRC { get; }

            internal TicketInfo( SteamAuthTicket handler, uint appID, byte[] ticket, uint ticketCRC )
            {
                _handler = handler;
                AppID = appID;
                Ticket = ticket;
                TicketCRC = ticketCRC;
            }

            /// <summary>
            /// Discards the ticket.
            /// </summary>
            public void Dispose()
            {
                if ( Interlocked.Exchange( ref _disposed, 1 ) == 0 )
                {
                    _handler.CancelAuthTicket( this );
                }

                System.GC.SuppressFinalize( this );
            }

            private readonly SteamAuthTicket _handler;
            private int _disposed;
        }
    }
}
