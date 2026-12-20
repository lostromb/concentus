#if NET8_0_OR_GREATER
namespace Concentus.Silk
{
    using Concentus.Common;
    using System;
    using System.Runtime.InteropServices;
    using System.Runtime.Intrinsics;

    internal static class DecodeCoreVector
    {
        /// <summary>
        /// The short-term prediction and the output of one subframe of DecodeCore.silk_decode_core, with the same results.
        /// Each output sample is added to the predictions of the samples after it as soon as it is known,
        /// so that a sample waits for one multiplication instead of the sum of all of them.
        /// </summary>
        /// <param name="sLPC_Q14">(I/O) MAX_LPC_ORDER samples of history, then the output samples</param>
        /// <param name="pres_Q14">(I) Excitation</param>
        /// <param name="A_Q12">(I) Prediction coefficients [order]</param>
        /// <param name="Gain_Q10">(I) Gain</param>
        /// <param name="xq">(O) Decoded speech</param>
        internal static void Synthesis(Span<int> sLPC_Q14, ReadOnlySpan<int> pres_Q14, ReadOnlySpan<short> A_Q12, int Gain_Q10, Span<short> xq)
        {
            Span<int> coefs = stackalloc int[SilkConstants.MAX_LPC_ORDER];
            coefs.Clear();
            for (int j = 0; j < A_Q12.Length; j++)
            {
                coefs[j] = VectorInlines.Factor(A_Q12[j]).ToScalar();
            }

            Vector128<int> coef0 = Vector128.Create<int>(coefs);
            Vector128<int> coef1 = Vector128.Create<int>(coefs.Slice(4));
            Vector128<int> coef2 = Vector128.Create<int>(coefs.Slice(8));
            Vector128<int> coef3 = Vector128.Create<int>(coefs.Slice(12));

            /* The predictions of the next MAX_LPC_ORDER samples */
            /* Avoids introducing a bias because silk_SMLAWB() always rounds to -inf */
            Vector128<int> rounding = Vector128.Create(A_Q12.Length >> 1);
            Vector128<int> pred0_Q10 = rounding, pred1_Q10 = rounding, pred2_Q10 = rounding, pred3_Q10 = rounding;

            for (int i = 0; i < SilkConstants.MAX_LPC_ORDER + pres_Q14.Length; i++)
            {
                Vector128<int> sample;
                if (i < SilkConstants.MAX_LPC_ORDER)
                {
                    sample = Vector128.Create(sLPC_Q14[i]);
                }
                else
                {
                    /* Add prediction to LPC excitation */
                    sample = Vector128.CreateScalarUnsafe(pres_Q14[i - SilkConstants.MAX_LPC_ORDER]) + (pred0_Q10 << 4);
                    sLPC_Q14[i] = sample.ToScalar();
                    sample = Vector128.Shuffle(sample, Vector128<int>.Zero);
                }

                pred0_Q10 = VectorInlines.silk_SMLAWB(VectorInlines.ShiftOut(pred0_Q10, pred1_Q10), sample, coef0);
                pred1_Q10 = VectorInlines.silk_SMLAWB(VectorInlines.ShiftOut(pred1_Q10, pred2_Q10), sample, coef1);
                pred2_Q10 = VectorInlines.silk_SMLAWB(VectorInlines.ShiftOut(pred2_Q10, pred3_Q10), sample, coef2);
                pred3_Q10 = VectorInlines.silk_SMLAWB(VectorInlines.ShiftOut(pred3_Q10, rounding), sample, coef3);
            }

            /* Scale with gain */
            ReadOnlySpan<int> output_Q14 = sLPC_Q14.Slice(SilkConstants.MAX_LPC_ORDER, pres_Q14.Length);
            Vector128<int> gain_Q10 = Vector128.Create(Gain_Q10);
            int n = 0;
            for (; n <= output_Q14.Length - Vector128<int>.Count; n += Vector128<int>.Count)
            {
                Vector128<int> scaled = VectorInlines.silk_RSHIFT_ROUND(VectorInlines.silk_SMULWW(Vector128.Create(output_Q14.Slice(n)), gain_Q10), 8);
                scaled = Vector128.Max(Vector128.Min(scaled, Vector128.Create((int)short.MaxValue)), Vector128.Create((int)short.MinValue));
                Vector128.Narrow(scaled, scaled).GetLower().CopyTo(xq.Slice(n));
            }

            for (; n < output_Q14.Length; n++)
            {
                xq[n] = (short)Inlines.silk_SAT16(Inlines.silk_RSHIFT_ROUND(Inlines.silk_SMULWW(output_Q14[n], Gain_Q10), 8));
            }
        }
    }
}
#endif
