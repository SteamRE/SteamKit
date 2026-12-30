using System;
using System.Runtime.CompilerServices;

namespace SteamKit2;

internal static class EnumExtensions
{
    extension<T>(T value) where T : struct, Enum
    {
        public bool HasAnyFlags( T flags ) => Unsafe.SizeOf<T>() switch
        {
            1 => ( Unsafe.BitCast<T, byte>( value ) & Unsafe.BitCast<T, byte>( flags ) ) != 0,
            2 => ( Unsafe.BitCast<T, ushort>( value ) & Unsafe.BitCast<T, ushort>( flags ) ) != 0,
            4 => ( Unsafe.BitCast<T, uint>( value ) & Unsafe.BitCast<T, uint>( flags ) ) != 0,
            8 => ( Unsafe.BitCast<T, ulong>( value ) & Unsafe.BitCast<T, ulong>( flags ) ) != 0,
            _ => throw new NotSupportedException(),
        };
    }
}
