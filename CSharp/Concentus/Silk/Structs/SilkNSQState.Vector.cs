#if NET8_0_OR_GREATER
namespace Concentus.Silk.Structs
{
    using Concentus.Common;
    using System;
    using System.Runtime.CompilerServices;
    using System.Runtime.Intrinsics;

    internal partial class SilkNSQState
    {
        /// <summary>
        /// silk_noise_shape_quantizer_del_dec with one decision state in each lane of the vectors, and the same results.
        /// A state that replaces another one does not copy its past samples: they stay where they were written, and
        /// "origin" says in which lane each state finds them.
        /// </summary>
        private unsafe void silk_noise_shape_quantizer_del_dec_vector(
            NSQ_del_dec_struct[] psDelDec,
            int signalType,
            ReadOnlySpan<int> x_Q10,
            Span<sbyte> pulses,
            int pulses_ptr,
            Span<short> xq,
            int xq_ptr,
            Span<int> sLTP_Q15,
            Span<int> delayedGain_Q10,
            ReadOnlySpan<short> a_Q12,
            ReadOnlySpan<short> b_Q14,
            ReadOnlySpan<short> AR_shp_Q13,
            int lag,
            int HarmShapeFIRPacked_Q14,
            int Tilt_Q14,
            int LF_shp_Q14,
            int Gain_Q16,
            int Lambda_Q10,
            int offset_Q10,
            int length,
            int subfr,
            int shapingLPCOrder,
            int predictLPCOrder,
            int warping_Q16,
            int nStates,
            ref int smpl_buf_idx,
            int decisionDelay)
        {
            Inlines.OpusAssert(nStates > 0 && nStates <= Vector128<int>.Count);
            Inlines.OpusAssert(predictLPCOrder == 10 || predictLPCOrder == 16);
            Inlines.OpusAssert((shapingLPCOrder & 1) == 0);

            int Gain_Q10 = Inlines.silk_RSHIFT(Gain_Q16, 6);
            int shp_lag_ptr = this.sLTP_shp_buf_idx - lag + SilkConstants.HARM_SHAPE_FIR_TAPS / 2;
            int pred_lag_ptr = this.sLTP_buf_idx - lag + SilkConstants.LTP_ORDER / 2;

            /* The states, one for each lane */
            Vector128<int>* sLPC_Q14 = stackalloc Vector128<int>[SilkConstants.MAX_LPC_ORDER + SilkConstants.MAX_SUB_FRAME_LENGTH];
            Vector128<int>* sAR2_Q14 = stackalloc Vector128<int>[SilkConstants.MAX_SHAPE_LPC_ORDER];
            Vector128<int>* RandState = stackalloc Vector128<int>[SilkConstants.DECISION_DELAY];
            Vector128<int>* Q_Q10 = stackalloc Vector128<int>[SilkConstants.DECISION_DELAY];
            Vector128<int>* Xq_Q14 = stackalloc Vector128<int>[SilkConstants.DECISION_DELAY];
            Vector128<int>* Pred_Q15 = stackalloc Vector128<int>[SilkConstants.DECISION_DELAY];
            Vector128<int>* Shape_Q14 = stackalloc Vector128<int>[SilkConstants.DECISION_DELAY];
            uint* origin = stackalloc uint[SilkConstants.DECISION_DELAY];
            int* LF_AR_lanes = stackalloc int[Vector128<int>.Count];
            int* Seed_lanes = stackalloc int[Vector128<int>.Count];
            int* SeedInit_lanes = stackalloc int[Vector128<int>.Count];
            int* RD_lanes = stackalloc int[Vector128<int>.Count];

            for (int k = 0; k < nStates; k++)
            {
                NSQ_del_dec_struct psDD = psDelDec[k];
                ToLane(psDD.sLPC_Q14.AsSpan(SilkConstants.NSQ_LPC_BUF_LENGTH - SilkConstants.MAX_LPC_ORDER, SilkConstants.MAX_LPC_ORDER), sLPC_Q14, k);
                ToLane(psDD.sAR2_Q14.AsSpan(0, shapingLPCOrder), sAR2_Q14, k);
                ToLane(psDD.RandState, RandState, k);
                ToLane(psDD.Q_Q10, Q_Q10, k);
                ToLane(psDD.Xq_Q14, Xq_Q14, k);
                ToLane(psDD.Pred_Q15, Pred_Q15, k);
                ToLane(psDD.Shape_Q14, Shape_Q14, k);
                LF_AR_lanes[k] = psDD.LF_AR_Q14;
                Seed_lanes[k] = psDD.Seed;
                SeedInit_lanes[k] = psDD.SeedInit;
                RD_lanes[k] = psDD.RD_Q10;
            }

            new Span<uint>(origin, SilkConstants.DECISION_DELAY).Fill(VectorInlines.SameLanes);
            Vector128<int> LF_AR_Q14 = Vector128.Load(LF_AR_lanes);
            Vector128<int> Seed = Vector128.Load(Seed_lanes);
            Vector128<int> RD_Q10 = Vector128.Load(RD_lanes);
            Vector128<int> LF_shape_Q14 = Shape_Q14[smpl_buf_idx];

            /* The coefficients */
            Vector128<int>* a = stackalloc Vector128<int>[SilkConstants.MAX_LPC_ORDER];
            for (int j = 0; j < predictLPCOrder; j++)
            {
                a[j] = VectorInlines.Factor(a_Q12[j]);
            }

            Vector128<int>* shp = stackalloc Vector128<int>[SilkConstants.MAX_SHAPE_LPC_ORDER];
            for (int j = 0; j < shapingLPCOrder; j++)
            {
                shp[j] = VectorInlines.Factor(AR_shp_Q13[j]);
            }

            Vector128<int> warping = VectorInlines.Factor(warping_Q16);
            Vector128<int> tilt = VectorInlines.Factor(Tilt_Q14);
            Vector128<int> LF_shp_bottom = VectorInlines.Factor(LF_shp_Q14);
            Vector128<int> LF_shp_top = VectorInlines.Factor(LF_shp_Q14 >> 16);
            Vector128<int> lambda = Vector128.Create((int)(short)Lambda_Q10);
            Vector128<int> offset = Vector128.Create(offset_Q10);
            Vector128<int> lanes = Vector128.Create(0, 1, 2, 3);
            Vector128<int> used = Vector128.LessThan(lanes, Vector128.Create(nStates));
            Vector128<int> never = Vector128.AndNot(Vector128.Create(int.MaxValue), used);

            for (int i = 0; i < length; i++)
            {
                /* Long-term prediction */
                int LTP_pred_Q14 = 0;
                if (signalType == SilkConstants.TYPE_VOICED)
                {
                    /* Avoids introducing a bias because Inlines.silk_SMLAWB() always rounds to -inf */
                    LTP_pred_Q14 = 2;
                    for (int j = 0; j < SilkConstants.LTP_ORDER; j++)
                    {
                        LTP_pred_Q14 = Inlines.silk_SMLAWB(LTP_pred_Q14, sLTP_Q15[pred_lag_ptr - j], b_Q14[j]);
                    }

                    LTP_pred_Q14 = Inlines.silk_LSHIFT(LTP_pred_Q14, 1);                          /* Q13 . Q14 */
                    pred_lag_ptr++;
                }

                /* Long-term shaping */
                int n_LTP_Q14 = 0;
                if (lag > 0)
                {
                    /* Symmetric, packed FIR coefficients */
                    n_LTP_Q14 = Inlines.silk_SMULWB(Inlines.silk_ADD32(this.sLTP_shp_Q14[shp_lag_ptr], this.sLTP_shp_Q14[shp_lag_ptr - 2]), HarmShapeFIRPacked_Q14);
                    n_LTP_Q14 = Inlines.silk_SMLAWT(n_LTP_Q14, this.sLTP_shp_Q14[shp_lag_ptr - 1], HarmShapeFIRPacked_Q14);
                    n_LTP_Q14 = Inlines.silk_SUB_LSHIFT32(LTP_pred_Q14, n_LTP_Q14, 2);            /* Q12 . Q14 */
                    shp_lag_ptr++;
                }

                /* Generate dither */
                Seed = Seed * 196314165 + Vector128.Create(907633515);
                Vector128<int> flip = Seed >> 31;

                /* Short-term prediction */
                Vector128<int>* psLPC_Q14 = sLPC_Q14 + SilkConstants.MAX_LPC_ORDER - 1 + i;
                Vector128<int> LPC_pred_Q14 = Vector128.Create(predictLPCOrder >> 1);
                for (int j = 0; j < predictLPCOrder; j++)
                {
                    LPC_pred_Q14 = VectorInlines.silk_SMLAWB(LPC_pred_Q14, psLPC_Q14[-j], a[j]);
                }

                LPC_pred_Q14 <<= 4;                                                               /* Q10 . Q14 */

                /* Noise shape feedback: the lowpass section, then the allpass sections */
                Vector128<int> tmp = VectorInlines.silk_SMLAWB(psLPC_Q14[0], sAR2_Q14[0], warping);
                Vector128<int> n_AR_Q14 = VectorInlines.silk_SMLAWB(Vector128.Create(shapingLPCOrder >> 1), tmp, shp[0]);
                Vector128<int> section = sAR2_Q14[0];
                sAR2_Q14[0] = tmp;
                for (int j = 1; j < shapingLPCOrder; j++)
                {
                    Vector128<int> next = sAR2_Q14[j];
                    tmp = VectorInlines.silk_SMLAWB(section, next - tmp, warping);
                    n_AR_Q14 = VectorInlines.silk_SMLAWB(n_AR_Q14, tmp, shp[j]);
                    sAR2_Q14[j] = tmp;
                    section = next;
                }

                n_AR_Q14 <<= 1;                                                                   /* Q11 . Q12 */
                n_AR_Q14 = VectorInlines.silk_SMLAWB(n_AR_Q14, LF_AR_Q14, tilt);                  /* Q12 */
                n_AR_Q14 <<= 2;                                                                   /* Q12 . Q14 */

                Vector128<int> n_LF_Q14 = VectorInlines.silk_SMULWB(LF_shape_Q14, LF_shp_bottom); /* Q12 */
                n_LF_Q14 = VectorInlines.silk_SMLAWB(n_LF_Q14, LF_AR_Q14, LF_shp_top);            /* Q12 */
                n_LF_Q14 <<= 2;                                                                   /* Q12 . Q14 */

                /* Input minus prediction plus noise feedback                       */
                /* r = x[ i ] - LTP_pred - LPC_pred + n_AR + n_Tilt + n_LF + n_LTP  */
                Vector128<int> r_Q10 = Vector128.Create(n_LTP_Q14) + LPC_pred_Q14 - (n_AR_Q14 + n_LF_Q14); /* Q14 */
                r_Q10 = Vector128.Create(x_Q10[i]) - VectorInlines.silk_RSHIFT_ROUND(r_Q10, 4);   /* Q10 */

                /* Flip sign depending on dither */
                r_Q10 = VectorInlines.NegateIf(r_Q10, flip);
                r_Q10 = Vector128.Max(Vector128.Min(r_Q10, Vector128.Create(30 << 10)), Vector128.Create(-(31 << 10)));

                /* Find two quantization level candidates and measure their rate-distortion */
                Vector128<int> q1_Q0 = (r_Q10 - offset) >> 10;
                Vector128<int> q1_Q10 = QuantizationLevel(q1_Q0, offset);
                Vector128<int> q2_Q10 = QuantizationLevel(q1_Q0 + Vector128<int>.One, offset);
                Vector128<int> rd1_Q10 = RateDistortion(r_Q10, q1_Q10, lambda);
                Vector128<int> rd2_Q10 = RateDistortion(r_Q10, q2_Q10, lambda);

                Vector128<int> first = Vector128.LessThan(rd1_Q10, rd2_Q10);
                Vector128<int> best_RD_Q10 = RD_Q10 + Vector128.Min(rd1_Q10, rd2_Q10);
                Vector128<int> second_RD_Q10 = RD_Q10 + Vector128.Max(rd1_Q10, rd2_Q10);
                Vector128<int> best_Q_Q10 = Vector128.ConditionalSelect(first, q1_Q10, q2_Q10);
                Vector128<int> second_Q_Q10 = Vector128.ConditionalSelect(first, q2_Q10, q1_Q10);

                smpl_buf_idx = (smpl_buf_idx - 1) & SilkConstants.DECISION_DELAY_MASK;                /* Index to newest samples              */
                int last_smple_idx = (smpl_buf_idx + decisionDelay) & SilkConstants.DECISION_DELAY_MASK; /* Index to decisionDelay old samples   */

                /* Find winner */
                int Winner_ind = VectorInlines.IndexOfMin((best_RD_Q10 & used) | never);

                /* Increase RD values of expired states */
                Vector128<int> rand = VectorInlines.PermuteLanes(RandState[last_smple_idx], VectorInlines.LaneControl(origin[last_smple_idx]));
                Vector128<int> winner_rand = VectorInlines.PermuteLanes(rand, VectorInlines.LaneControl((uint)Winner_ind * 0x01010101));
                Vector128<int> expired = Vector128.AndNot(Vector128.Create(int.MaxValue >> 4), Vector128.Equals(rand, winner_rand));
                best_RD_Q10 += expired;
                second_RD_Q10 += expired;

                /* Find worst in first set and best in second set */
                int RDmax_ind = VectorInlines.IndexOfMin((~best_RD_Q10 & used) | never);
                int RDmin_ind = VectorInlines.IndexOfMin((second_RD_Q10 & used) | never);

                /* Replace a state if best from second set outperforms worst in first set */
                Vector128<int> Q = best_Q_Q10;
                Vector128<int> RD = best_RD_Q10;
                if (second_RD_Q10.GetElement(RDmin_ind) < best_RD_Q10.GetElement(RDmax_ind))
                {
                    uint sources = VectorInlines.ReplaceLane(RDmax_ind, RDmin_ind);
                    Vector128<byte> control = VectorInlines.LaneControl(sources);
                    Vector128<int> replaced = Vector128.Equals(lanes, Vector128.Create(RDmax_ind));

                    for (int j = 0; j < SilkConstants.MAX_LPC_ORDER; j++)
                    {
                        psLPC_Q14[-j] = VectorInlines.PermuteLanes(psLPC_Q14[-j], control);
                    }

                    for (int j = 0; j < shapingLPCOrder; j++)
                    {
                        sAR2_Q14[j] = VectorInlines.PermuteLanes(sAR2_Q14[j], control);
                    }

                    VectorInlines.PermuteBytes(origin, SilkConstants.DECISION_DELAY, sources);
                    SeedInit_lanes[RDmax_ind] = SeedInit_lanes[RDmin_ind];
                    Seed = VectorInlines.PermuteLanes(Seed, control);
                    flip = VectorInlines.PermuteLanes(flip, control);
                    LPC_pred_Q14 = VectorInlines.PermuteLanes(LPC_pred_Q14, control);
                    n_AR_Q14 = VectorInlines.PermuteLanes(n_AR_Q14, control);
                    n_LF_Q14 = VectorInlines.PermuteLanes(n_LF_Q14, control);
                    Q = Vector128.ConditionalSelect(replaced, VectorInlines.PermuteLanes(second_Q_Q10, control), Q);
                    RD = Vector128.ConditionalSelect(replaced, VectorInlines.PermuteLanes(second_RD_Q10, control), RD);
                }

                /* Write samples from winner to output and long-term filter states */
                if (subfr > 0 || i >= decisionDelay)
                {
                    int sample = last_smple_idx * Vector128<int>.Count + (int)((origin[last_smple_idx] >> (Winner_ind * 8)) & 0xFF);
                    pulses[pulses_ptr + i - decisionDelay] = (sbyte)Inlines.silk_RSHIFT_ROUND(((int*)Q_Q10)[sample], 10);
                    xq[xq_ptr + i - decisionDelay] = (short)Inlines.silk_SAT16(Inlines.silk_RSHIFT_ROUND(
                        Inlines.silk_SMULWW(((int*)Xq_Q14)[sample], delayedGain_Q10[last_smple_idx]), 8));
                    this.sLTP_shp_Q14[this.sLTP_shp_buf_idx - decisionDelay] = ((int*)Shape_Q14)[sample];
                    sLTP_Q15[this.sLTP_buf_idx - decisionDelay] = ((int*)Pred_Q15)[sample];
                }

                this.sLTP_shp_buf_idx++;
                this.sLTP_buf_idx++;

                /* Quantized excitation, with the predictions */
                Vector128<int> LPC_exc_Q14 = VectorInlines.NegateIf(Q << 4, flip) + Vector128.Create(LTP_pred_Q14);
                Vector128<int> xq_Q14 = LPC_exc_Q14 + LPC_pred_Q14;

                /* Update states */
                LF_AR_Q14 = xq_Q14 - n_AR_Q14;
                LF_shape_Q14 = LF_AR_Q14 - n_LF_Q14;
                Seed += VectorInlines.silk_RSHIFT_ROUND(Q, 10);
                RD_Q10 = RD;
                psLPC_Q14[1] = xq_Q14;
                Xq_Q14[smpl_buf_idx] = xq_Q14;
                Q_Q10[smpl_buf_idx] = Q;
                Pred_Q15[smpl_buf_idx] = LPC_exc_Q14 << 1;
                Shape_Q14[smpl_buf_idx] = LF_shape_Q14;
                RandState[smpl_buf_idx] = Seed;
                origin[smpl_buf_idx] = VectorInlines.SameLanes;
                delayedGain_Q10[smpl_buf_idx] = Gain_Q10;
            }

            LF_AR_Q14.Store(LF_AR_lanes);
            Seed.Store(Seed_lanes);
            RD_Q10.Store(RD_lanes);
            for (int k = 0; k < nStates; k++)
            {
                NSQ_del_dec_struct psDD = psDelDec[k];

                /* The newest samples go at the start for the next subframe, and after the subframe for silk_NSQ_del_dec */
                Span<int> newest = psDD.sLPC_Q14.AsSpan(SilkConstants.NSQ_LPC_BUF_LENGTH - SilkConstants.MAX_LPC_ORDER, SilkConstants.MAX_LPC_ORDER);
                FromLane(sLPC_Q14 + length, k, newest);
                newest.CopyTo(psDD.sLPC_Q14.AsSpan(length + SilkConstants.NSQ_LPC_BUF_LENGTH - SilkConstants.MAX_LPC_ORDER));
                FromLane(sAR2_Q14, k, psDD.sAR2_Q14.AsSpan(0, shapingLPCOrder));
                for (int j = 0; j < SilkConstants.DECISION_DELAY; j++)
                {
                    int sample = j * Vector128<int>.Count + (int)((origin[j] >> (k * 8)) & 0xFF);
                    psDD.RandState[j] = ((int*)RandState)[sample];
                    psDD.Q_Q10[j] = ((int*)Q_Q10)[sample];
                    psDD.Xq_Q14[j] = ((int*)Xq_Q14)[sample];
                    psDD.Pred_Q15[j] = ((int*)Pred_Q15)[sample];
                    psDD.Shape_Q14[j] = ((int*)Shape_Q14)[sample];
                }

                psDD.LF_AR_Q14 = LF_AR_lanes[k];
                psDD.Seed = Seed_lanes[k];
                psDD.SeedInit = SeedInit_lanes[k];
                psDD.RD_Q10 = RD_lanes[k];
            }
        }

        /// <summary>
        /// The reconstruction value of a level: nearer to zero by QUANT_LEVEL_ADJUST_Q10, except for zero itself.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<int> QuantizationLevel(Vector128<int> q_Q0, Vector128<int> offset_Q10)
        {
            Vector128<int> adjust = Vector128.Create(SilkConstants.QUANT_LEVEL_ADJUST_Q10);
            return (q_Q0 << 10) + offset_Q10
                - (Vector128.GreaterThan(q_Q0, Vector128<int>.Zero) & adjust)
                + (Vector128.LessThan(q_Q0, Vector128<int>.Zero) & adjust);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<int> RateDistortion(Vector128<int> r_Q10, Vector128<int> q_Q10, Vector128<int> lambda_Q10)
        {
            Vector128<int> rr_Q10 = r_Q10 - q_Q10;
            return (Vector128.Abs(q_Q10) * lambda_Q10 + rr_Q10 * rr_Q10) >> 10;
        }

        private static unsafe void ToLane(ReadOnlySpan<int> source, Vector128<int>* vectors, int lane)
        {
            int* destination = (int*)vectors + lane;
            for (int i = 0; i < source.Length; i++)
            {
                destination[i * Vector128<int>.Count] = source[i];
            }
        }

        private static unsafe void FromLane(Vector128<int>* vectors, int lane, Span<int> destination)
        {
            int* source = (int*)vectors + lane;
            for (int i = 0; i < destination.Length; i++)
            {
                destination[i] = source[i * Vector128<int>.Count];
            }
        }
    }
}
#endif
