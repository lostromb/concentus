#if NET8_0_OR_GREATER
namespace Concentus.Silk
{
    using Concentus.Common;
    using System;
    using System.Runtime.CompilerServices;
    using System.Runtime.Intrinsics;

    /// <summary>
    /// The filters on a warped frequency axis, with the same results as the scalar ones.
    /// Each allpass section needs the output of the section before it for the same sample, so the sections of one
    /// sample cannot go together. Here each section works one sample behind the section before it instead:
    /// then all of them only need outputs of earlier steps.
    /// </summary>
    internal static unsafe class WarpedFilterVector
    {
        private const int MAX_VECTORS = SilkConstants.MAX_SHAPE_LPC_ORDER / 4;

        /// <summary>
        /// The next output of four sections: state = section below's last input + (own last output - section below's output) * warping
        /// </summary>
        /// <param name="output">The last output of these sections</param>
        /// <param name="below">The last output of the sections below these, the input of the first one in the last place</param>
        /// <param name="input">The last input of these sections, replaced by the new one</param>
        /// <param name="warping">The warping factor</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<int> Allpass(Vector128<int> output, Vector128<int> below, ref Vector128<int> input, Vector128<int> warping)
        {
            Vector128<int> next = VectorInlines.ShiftIn(below, output);
            Vector128<int> result = VectorInlines.silk_SMLAWB(input, output - next, warping);
            input = next;
            return result;
        }

        /// <summary>
        /// The sums of Autocorrelation.silk_warped_autocorrelation, in corr_QC [order + 1]
        /// </summary>
        internal static void Autocorrelation(Span<long> corr_QC, ReadOnlySpan<short> input, int warping_Q16, int order)
        {
            int vectors = (order + 3) / 4;
            Vector128<int>* output = stackalloc Vector128<int>[MAX_VECTORS];
            Vector128<int>* last = stackalloc Vector128<int>[MAX_VECTORS];
            Vector128<int>* delayed = stackalloc Vector128<int>[MAX_VECTORS];
            Vector128<long>* sums = stackalloc Vector128<long>[2 * MAX_VECTORS];
            Vector128<int>* dropped = stackalloc Vector128<int>[MAX_VECTORS];
            new Span<Vector128<int>>(output, MAX_VECTORS).Clear();
            new Span<Vector128<int>>(last, MAX_VECTORS).Clear();
            new Span<Vector128<int>>(delayed, MAX_VECTORS).Clear();
            new Span<Vector128<long>>(sums, 2 * MAX_VECTORS).Clear();
            new Span<Vector128<int>>(dropped, MAX_VECTORS).Clear();

            Vector128<int> warping = VectorInlines.Factor(warping_Q16);
            long energy = 0;

            /* After the last sample, zeros go in until the last section has seen it */
            for (int n = 0; n < input.Length + vectors * 4 - 1; n++)
            {
                int sample = n < input.Length ? input[n] : 0;
                energy += sample * sample;

                Vector128<int> below = Vector128.Create(sample << 14);
                Vector128<int> delayed_below = Vector128.Create(sample);
                for (int v = 0; v < vectors; v++)
                {
                    Vector128<int> own = output[v];
                    Vector128<int> own_delayed = delayed[v];
                    Vector128<int> result = Allpass(own, below, ref last[v], warping);
                    Vector128<int> samples = VectorInlines.ShiftIn(delayed_below, own_delayed);

                    /* Each product loses its low 4 bits before it is added: these are added apart, and taken off at the end */
                    VectorInlines.silk_SMLAL(ref sums[2 * v], ref sums[2 * v + 1], result, samples);
                    dropped[v] += (result * samples) & Vector128.Create(15);

                    output[v] = result;
                    delayed[v] = samples;
                    below = own;
                    delayed_below = own_delayed;
                }
            }

            corr_QC[0] = energy << 10;
            for (int i = 0; i < order; i++)
            {
                (Vector128<long> lower, Vector128<long> upper) = VectorInlines.InOrder(sums[i / 4 * 2], sums[i / 4 * 2 + 1]);
                long sum = (i & 2) == 0 ? lower.GetElement(i & 1) : upper.GetElement(i & 1);
                corr_QC[i + 1] = (sum - dropped[i / 4].GetElement(i & 3)) >> 4;
            }
        }

        /// <summary>
        /// Filters.silk_warped_LPC_analysis_filter
        /// </summary>
        internal static void Analysis(Span<int> state, Span<int> res_Q2, ReadOnlySpan<short> coef_Q13, ReadOnlySpan<short> input, int lambda_Q16)
        {
            int order = coef_Q13.Length;
            int vectors = (order + 3) / 4;
            Vector128<int>* output = stackalloc Vector128<int>[MAX_VECTORS];
            Vector128<int>* last = stackalloc Vector128<int>[MAX_VECTORS];
            Vector128<int>* active = stackalloc Vector128<int>[MAX_VECTORS];
            Vector128<int>* acc_Q11 = stackalloc Vector128<int>[MAX_VECTORS];
            Vector128<int>* coef = stackalloc Vector128<int>[MAX_VECTORS];
            new Span<Vector128<int>>(active, MAX_VECTORS).Clear();
            new Span<Vector128<int>>(acc_Q11, MAX_VECTORS).Clear();

            for (int i = 0; i < vectors * 4; i++)
            {
                ((int*)output)[i] = i < order ? state[i + 1] : 0;
                ((int*)last)[i] = i <= order ? state[i] : 0;
                ((int*)coef)[i] = i < order ? VectorInlines.Factor(coef_Q13[i]).ToScalar() : 0;
            }

            Vector128<int> warping = VectorInlines.Factor(lambda_Q16);
            Vector128<int> rounding = Vector128.Create(order >> 1);
            int delay = vectors * 4 - 1;
            for (int n = 0; n < input.Length + delay; n++)
            {
                /* A section works on the samples of this call only, and keeps its state before and after them */
                bool more = n < input.Length;
                Vector128<int> below = Vector128<int>.Zero;
                Vector128<int> active_below = Vector128.Create(more ? -1 : 0);
                Vector128<int> acc_below = rounding;
                for (int v = 0; v < vectors; v++)
                {
                    Vector128<int> own = output[v];
                    Vector128<int> own_active = active[v];
                    Vector128<int> own_acc = acc_Q11[v];
                    Vector128<int> result = Allpass(own, below, ref last[v], warping);
                    active[v] = VectorInlines.ShiftIn(active_below, own_active);
                    acc_Q11[v] = VectorInlines.silk_SMLAWB(VectorInlines.ShiftIn(acc_below, own_acc), result, coef[v]);
                    output[v] = Vector128.ConditionalSelect(active[v], result, own);
                    below = own;
                    active_below = own_active;
                    acc_below = own_acc;
                }

                /* The first section is a lowpass: the sample only counts as its last input */
                last[0] |= Vector128.CreateScalar(more ? input[n] << 14 : 0);

                if (n >= delay)
                {
                    res_Q2[n - delay] = (input[n - delay] << 2) - Inlines.silk_RSHIFT_ROUND(acc_Q11[vectors - 1].GetElement(3), 9);
                }
            }

            state[0] = input[input.Length - 1] << 14;
            new ReadOnlySpan<int>(output, order).CopyTo(state.Slice(1));
        }
    }
}
#endif
