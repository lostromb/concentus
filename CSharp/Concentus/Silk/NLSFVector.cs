#if NET8_0_OR_GREATER
namespace Concentus.Silk
{
    using Concentus.Common;
    using System;
    using System.Runtime.CompilerServices;
    using System.Runtime.Intrinsics;

    internal static class NLSFVector
    {
        /// <summary>
        /// NLSF.silk_NLSF_del_dec_quant with one state in each lane of the vectors, and the same results.
        /// </summary>
        internal static unsafe int silk_NLSF_del_dec_quant(
            Span<sbyte> indices,
            ReadOnlySpan<short> x_Q10,
            ReadOnlySpan<short> w_Q5,
            ReadOnlySpan<byte> pred_coef_Q8,
            ReadOnlySpan<short> ec_ix,
            ReadOnlySpan<byte> ec_rates_Q5,
            int quant_step_size_Q16,
            short inv_quant_step_size_Q6,
            int mu_Q20,
            int order,
            int limit_Q25)
        {
            Inlines.OpusAssert(SilkConstants.NLSF_QUANT_DEL_DEC_STATES == Vector128<int>.Count);
            Inlines.OpusAssert(order > 2);

            /* The indices of the four states, a byte for each */
            uint* ind = stackalloc uint[SilkConstants.MAX_LPC_ORDER];
            Vector128<int> step_Q16 = Vector128.Create((int)(short)quant_step_size_Q16);
            Vector128<int> inv_step_Q6 = Vector128.Create((int)inv_quant_step_size_Q6);
            Vector128<int> lanes = Vector128.Create(0, 1, 2, 3);
            Vector128<int> prev_out_Q10 = Vector128<int>.Zero;
            Vector128<int> RD_Q25 = Vector128<int>.Zero;

            for (int i = order - 1; ; i--)
            {
                Vector128<int> in_Q10 = Vector128.Create((int)x_Q10[i]);
                Vector128<int> pred_Q10 = (prev_out_Q10 * Vector128.Create((int)pred_coef_Q8[i])) >> 8;
                Vector128<int> ind0 = (inv_step_Q6 * Short(in_Q10 - pred_Q10)) >> 16;
                ind0 = Vector128.Max(ind0, Vector128.Create(0 - SilkConstants.NLSF_QUANT_MAX_AMPLITUDE_EXT));
                ind0 = Vector128.Min(ind0, Vector128.Create(SilkConstants.NLSF_QUANT_MAX_AMPLITUDE_EXT - 1));
                Vector128<int> ind1 = ind0 + Vector128<int>.One;

                /* The output and the RD value for both indices of each state */
                ulong rates_Q5 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.AsRef(in ec_rates_Q5.Slice(ec_ix[i], sizeof(ulong))[0]));
                Vector128<int> out0_Q10 = Short(Level(ind0, step_Q16) + pred_Q10);
                Vector128<int> out1_Q10 = Short(Level(ind1, step_Q16) + pred_Q10);
                Vector128<int> RD0_Q25 = RD_Q25 + Cost(in_Q10 - out0_Q10, w_Q5[i], Rate(ind0, rates_Q5), mu_Q20);
                Vector128<int> RD1_Q25 = RD_Q25 + Cost(in_Q10 - out1_Q10, w_Q5[i], Rate(ind1, rates_Q5), mu_Q20);

                /* The RD values only grow from here on */
                Vector128<int> RD_min_Q25 = Vector128.Min(RD0_Q25, RD1_Q25);
                if (Vector128.GreaterThanOrEqualAll(RD_min_Q25, Vector128.Create(limit_Q25)))
                {
                    return RD_min_Q25.GetElement(VectorInlines.IndexOfMin(RD_min_Q25));
                }

                if (i >= order - 2)
                {
                    /* There are one, then two different states: the other lanes hold copies, and take the second index */
                    Vector128<int> second = i == order - 1 ? Vector128.Create(0, -1, 0, -1) : Vector128.Create(0, 0, -1, -1);
                    prev_out_Q10 = Vector128.ConditionalSelect(second, out1_Q10, out0_Q10);
                    RD_Q25 = Vector128.ConditionalSelect(second, RD1_Q25, RD0_Q25);
                    ind[i] = Bytes(ind0 - second);
                }
                else if (i > 0)
                {
                    /* The better index of each state, and the other one */
                    Vector128<int> upper = Vector128.GreaterThan(RD0_Q25, RD1_Q25);
                    Vector128<int> RD_max_Q25 = Vector128.Max(RD0_Q25, RD1_Q25);
                    Vector128<int> prev_out_max_Q10 = Vector128.ConditionalSelect(upper, out0_Q10, out1_Q10);
                    prev_out_Q10 = Vector128.ConditionalSelect(upper, out1_Q10, out0_Q10);
                    RD_Q25 = RD_min_Q25;
                    uint sources = VectorInlines.SameLanes;
                    ind0 -= upper;
                    Vector128<int> ind_max = ind1 + upper;

                    /* Compare the highest RD value of the winning half with the lowest one in the losing half, and copy if necessary */
                    while (true)
                    {
                        int ind_min_max = VectorInlines.IndexOfMin(RD_max_Q25);
                        int ind_max_min = VectorInlines.IndexOfMin(~RD_min_Q25);
                        if (RD_max_Q25.GetElement(ind_min_max) >= RD_min_Q25.GetElement(ind_max_min))
                        {
                            break;
                        }

                        Vector128<int> replaced = Vector128.Equals(lanes, Vector128.Create(ind_max_min));
                        RD_Q25 = Vector128.ConditionalSelect(replaced, Vector128.Create(RD_max_Q25.GetElement(ind_min_max)), RD_Q25);
                        prev_out_Q10 = Vector128.ConditionalSelect(replaced, Vector128.Create(prev_out_max_Q10.GetElement(ind_min_max)), prev_out_Q10);
                        ind0 = Vector128.ConditionalSelect(replaced, Vector128.Create(ind_max.GetElement(ind_min_max)), ind0);
                        RD_min_Q25 = Vector128.AndNot(RD_min_Q25, replaced);
                        RD_max_Q25 = Vector128.ConditionalSelect(Vector128.Equals(lanes, Vector128.Create(ind_min_max)), Vector128.Create(int.MaxValue), RD_max_Q25);
                        sources = (sources & ~(0xFFu << (ind_max_min * 8))) | ((uint)ind_min_max << (ind_max_min * 8));
                    }

                    if (sources != VectorInlines.SameLanes)
                    {
                        VectorInlines.PermuteBytes(ind, SilkConstants.MAX_LPC_ORDER, sources);
                    }

                    ind[i] = Bytes(ind0);
                }
                else
                {
                    /* Last sample: find winner, copy indices and return RD value */
                    ind[0] = Bytes(ind0);
                    int winner = VectorInlines.IndexOfMin(RD0_Q25);
                    int winner1 = VectorInlines.IndexOfMin(RD1_Q25);
                    int min_Q25 = RD0_Q25.GetElement(winner);
                    int add = 0;
                    if (RD1_Q25.GetElement(winner1) < min_Q25)
                    {
                        min_Q25 = RD1_Q25.GetElement(winner1);
                        winner = winner1;
                        add = 1;
                    }

                    for (int j = 0; j < order; j++)
                    {
                        indices[j] = (sbyte)(ind[j] >> (winner * 8));
                    }

                    indices[0] += (sbyte)add;
                    Inlines.OpusAssert(min_Q25 >= 0);
                    return min_Q25;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<int> Short(Vector128<int> a)
        {
            return (a << 16) >> 16;
        }

        /// <summary>
        /// The low byte of each value
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint Bytes(Vector128<int> a)
        {
            return VectorInlines.Permute(a.AsByte(), Vector128.Create((byte)0, 4, 8, 12, 0, 4, 8, 12, 0, 4, 8, 12, 0, 4, 8, 12)).AsUInt32().ToScalar();
        }

        /// <summary>
        /// The reconstruction value of an index: nearer to zero by NLSF_QUANT_LEVEL_ADJ, except for zero itself.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<int> Level(Vector128<int> index, Vector128<int> step_Q16)
        {
            Vector128<int> adjust = Vector128.Create((int)(SilkConstants.NLSF_QUANT_LEVEL_ADJ * (1 << 10) + 0.5));
            Vector128<int> level_Q10 = (index << 10)
                - (Vector128.GreaterThan(index, Vector128<int>.Zero) & adjust)
                + (Vector128.LessThan(index, Vector128<int>.Zero) & adjust);
            return (level_Q10 * step_Q16) >> 16;
        }

        /// <summary>
        /// The rate of an index: from the table below NLSF_QUANT_MAX_AMPLITUDE, then 43 more for each step.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<int> Rate(Vector128<int> index, ulong rates_Q5)
        {
            Vector128<int> amplitude = Vector128.Abs(index);
            Vector128<int> max = Vector128.Create(SilkConstants.NLSF_QUANT_MAX_AMPLITUDE);

            /* The first byte of each lane selects the rate, the others select nothing */
            Vector128<byte> control = ((index + max) | Vector128.Create(unchecked((int)0xFFFFFF00))).AsByte();
            Vector128<int> table = VectorInlines.Permute(Vector128.CreateScalar(rates_Q5).AsByte(), control).AsInt32();
            Vector128<int> beyond = (amplitude - max) * Vector128.Create(43) + Vector128.Create(280);
            return Vector128.ConditionalSelect(Vector128.LessThan(amplitude, max), table, beyond);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<int> Cost(Vector128<int> diff_Q10, int w_Q5, Vector128<int> rate_Q5, int mu_Q20)
        {
            diff_Q10 = Short(diff_Q10);
            return diff_Q10 * diff_Q10 * Vector128.Create(w_Q5) + rate_Q5 * Vector128.Create((int)(short)mu_Q20);
        }
    }
}
#endif
