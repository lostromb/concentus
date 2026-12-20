#if NET8_0_OR_GREATER
namespace Concentus.Common
{
    using System.Numerics;
    using System.Runtime.CompilerServices;
    using System.Runtime.Intrinsics;
    using System.Runtime.Intrinsics.Arm;
    using System.Runtime.Intrinsics.X86;

    /// <summary>
    /// The fixed point macros of <see cref="Inlines"/> on four values at a time, with exactly the same results.
    /// </summary>
    internal static class VectorInlines
    {
        /// <summary>
        /// Lane numbers, one in each byte, that leave every lane where it is.
        /// </summary>
        internal const uint SameLanes = 0x03020100;

        /// <summary>
        /// The low 16 bits of a factor, in the form that <see cref="silk_SMULWB"/> takes on this processor.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<int> Factor(int b)
        {
            return Vector128.Create(AdvSimd.IsSupported ? b << 16 >> 1 : Sse41.IsSupported ? b << 16 : (short)b);
        }

        /// <summary>
        /// (a * (short)b) >> 16
        /// </summary>
        /// <param name="a">The values</param>
        /// <param name="factor">b, from <see cref="Factor"/></param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<int> silk_SMULWB(Vector128<int> a, Vector128<int> factor)
        {
            if (AdvSimd.IsSupported)
            {
                // (2 * a * (b << 15)) >> 32
                return AdvSimd.MultiplyDoublingSaturateHigh(a, factor);
            }

            if (Sse41.IsSupported)
            {
                // (a * (b << 16)) >> 32, the even and the odd values apart
                Vector128<int> even = Sse41.Multiply(a, factor).AsInt32();
                Vector128<int> odd = Sse41.Multiply(Sse2.ShiftRightLogical(a.AsInt64(), 32).AsInt32(), Sse2.ShiftRightLogical(factor.AsInt64(), 32).AsInt32()).AsInt32();
                return Sse41.Blend(Sse2.ShiftRightLogical(even.AsInt64(), 32).AsInt16(), odd.AsInt16(), 0xCC).AsInt32();
            }

            return ((a >> 16) * factor) + (((a & Vector128.Create(0xFFFF)) * factor) >> 16);
        }

        /// <summary>
        /// a + ((b * (short)c) >> 16)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<int> silk_SMLAWB(Vector128<int> a, Vector128<int> b, Vector128<int> factor)
        {
            return a + silk_SMULWB(b, factor);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<int> silk_RSHIFT_ROUND(Vector128<int> a, int shift)
        {
            return ((a >> (shift - 1)) + Vector128<int>.One) >> 1;
        }

        /// <summary>
        /// (a * b) >> 16
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<int> silk_SMULWW(Vector128<int> a, Vector128<int> b)
        {
            if (AdvSimd.IsSupported)
            {
                Vector64<int> lower = AdvSimd.ShiftRightLogicalNarrowingLower(AdvSimd.MultiplyWideningLower(a.GetLower(), b.GetLower()).AsInt64(), 16);
                return AdvSimd.ShiftRightLogicalNarrowingUpper(lower, AdvSimd.MultiplyWideningUpper(a, b), 16);
            }

            if (Sse41.IsSupported)
            {
                Vector128<long> even = Sse41.Multiply(a, b);
                Vector128<long> odd = Sse41.Multiply(Sse2.ShiftRightLogical(a.AsInt64(), 32).AsInt32(), Sse2.ShiftRightLogical(b.AsInt64(), 32).AsInt32());
                return Sse41.Blend(Sse2.ShiftRightLogical(even, 16).AsInt16(), Sse2.ShiftLeftLogical(odd, 16).AsInt16(), 0xCC).AsInt32();
            }

            return silk_SMULWB(a, (b << 16) >> 16) + a * ((b >> 16) + ((b >> 15) & Vector128<int>.One));
        }

        /// <summary>
        /// sum + a * b in 64 bits, split in two vectors whose order depends on the processor: see <see cref="InOrder"/>
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void silk_SMLAL(ref Vector128<long> sum1, ref Vector128<long> sum2, Vector128<int> a, Vector128<int> b)
        {
            if (AdvSimd.IsSupported)
            {
                sum1 = AdvSimd.MultiplyWideningLowerAndAdd(sum1, a.GetLower(), b.GetLower());
                sum2 = AdvSimd.MultiplyWideningUpperAndAdd(sum2, a, b);
            }
            else if (Sse41.IsSupported)
            {
                sum1 += Sse41.Multiply(a, b);
                sum2 += Sse41.Multiply(Sse2.ShiftRightLogical(a.AsInt64(), 32).AsInt32(), Sse2.ShiftRightLogical(b.AsInt64(), 32).AsInt32());
            }
            else
            {
                sum1 += Vector128.WidenLower(a) * Vector128.WidenLower(b);
                sum2 += Vector128.WidenUpper(a) * Vector128.WidenUpper(b);
            }
        }

        /// <summary>
        /// The sums of <see cref="silk_SMLAL"/> in the order of the values.
        /// </summary>
        internal static (Vector128<long> Lower, Vector128<long> Upper) InOrder(Vector128<long> sum1, Vector128<long> sum2)
        {
            return !AdvSimd.IsSupported && Sse41.IsSupported
                ? (Sse2.UnpackLow(sum1, sum2), Sse2.UnpackHigh(sum1, sum2))
                : (sum1, sum2);
        }

        /// <summary>
        /// Adds the eight products a * b to four sums, to be added together at the end.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<int> MAC16_16(Vector128<int> sum, Vector128<short> a, Vector128<short> b)
        {
            if (AdvSimd.IsSupported)
            {
                return AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLowerAndAdd(sum, a.GetLower(), b.GetLower()), a, b);
            }

            if (Sse2.IsSupported)
            {
                return sum + Sse2.MultiplyAddAdjacent(a, b);
            }

            return sum + Vector128.WidenLower(a) * Vector128.WidenLower(b) + Vector128.WidenUpper(a) * Vector128.WidenUpper(b);
        }

        /// <summary>
        /// The values moved up by one, with the last value of the vector below in the first place.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<int> ShiftIn(Vector128<int> below, Vector128<int> a)
        {
            if (AdvSimd.IsSupported)
            {
                return AdvSimd.ExtractVector128(below, a, 3);
            }

            if (Ssse3.IsSupported)
            {
                return Ssse3.AlignRight(a, below, 12);
            }

            return Vector128.Shuffle(a, Vector128.Create(0, 0, 1, 2)).WithElement(0, below.GetElement(3));
        }

        /// <summary>
        /// The values moved down by one, with the first value of the vector above in the last place.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<int> ShiftOut(Vector128<int> a, Vector128<int> above)
        {
            if (AdvSimd.IsSupported)
            {
                return AdvSimd.ExtractVector128(a, above, 1);
            }

            if (Ssse3.IsSupported)
            {
                return Ssse3.AlignRight(above, a, 4);
            }

            return Vector128.Shuffle(a, Vector128.Create(1, 2, 3, 3)).WithElement(3, above.ToScalar());
        }

        /// <summary>
        /// The values with their sign changed where the mask is -1, unchanged where it is 0.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<int> NegateIf(Vector128<int> a, Vector128<int> mask)
        {
            return (a ^ mask) - mask;
        }

        /// <summary>
        /// Bytes of a vector in the order that the control says.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<byte> Permute(Vector128<byte> a, Vector128<byte> control)
        {
            // Vector128.Shuffle is slow in .NET 8 when the control is not a constant
            return Ssse3.IsSupported ? Ssse3.Shuffle(a, control)
                : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup(a, control)
                : Vector128.Shuffle(a, control);
        }

        /// <summary>
        /// Lane numbers that bring one lane to the place of another, and leave the others where they are.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static uint ReplaceLane(int replaced, int by)
        {
            return (SameLanes & ~(0xFFu << (replaced * 8))) | ((uint)by << (replaced * 8));
        }

        /// <summary>
        /// The control for <see cref="PermuteLanes"/> from a lane number in each byte.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<byte> LaneControl(uint lanes)
        {
            Vector128<byte> repeated = Permute(
                Vector128.CreateScalarUnsafe(lanes).AsByte(),
                Vector128.Create((byte)0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3));
            return ((repeated.AsInt32() << 2) + Vector128.Create(0x03020100)).AsByte();
        }

        /// <summary>
        /// The four values in the order of the lane numbers, from <see cref="LaneControl"/>
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<int> PermuteLanes(Vector128<int> a, Vector128<byte> control)
        {
            return Permute(a.AsByte(), control).AsInt32();
        }

        /// <summary>
        /// Puts four bytes after four bytes in the order of the lane numbers.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe void PermuteBytes(uint* history, int count, uint lanes)
        {
            Vector128<byte> control = (Vector128.Create(lanes) + Vector128.Create(0u, 0x04040404, 0x08080808, 0x0C0C0C0C)).AsByte();
            for (int i = 0; i < count; i += Vector128<uint>.Count)
            {
                Permute(Vector128.Load(history + i).AsByte(), control).AsUInt32().Store(history + i);
            }
        }

        /// <summary>
        /// The index of the smallest value, the first one when there are more.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int IndexOfMin(Vector128<int> a)
        {
            Vector128<int> min = Vector128.Min(a, Vector128.Shuffle(a, Vector128.Create(2, 3, 0, 1)));
            min = Vector128.Min(min, Vector128.Shuffle(min, Vector128.Create(1, 0, 3, 2)));
            return BitOperations.TrailingZeroCount(Vector128.Equals(a, min).ExtractMostSignificantBits());
        }
    }
}
#endif
