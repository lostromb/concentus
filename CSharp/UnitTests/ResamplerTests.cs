using System;
using Concentus;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace UnitTests
{
    /// <summary>
    /// Resamplers of the same rates and quality share their sinc table: each resamples as one of a table of its own, and one
    /// whose rates change takes the table of its new rates.
    /// </summary>
    [TestClass]
    public class ResamplerTests
    {
        private static short[] Tone(int rate, int count)
        {
            var pcm = new short[count];
            for (int i = 0; i < count; i++)
                pcm[i] = (short)(9000 * Math.Sin(2 * Math.PI * 997 * i / rate) + 3000 * Math.Sin(2 * Math.PI * 6100 * i / rate));
            return pcm;
        }

        private static short[] Resample(IResampler resampler, short[] input, int outRate, int inRate)
        {
            var output = new short[input.Length * outRate / inRate + 64];
            int written = 0;
            // of chunks of a frame of AAC, as the resampler is fed
            for (int at = 0; at < input.Length; at += 1024)
            {
                int inLen = Math.Min(1024, input.Length - at), outLen = output.Length - written;
                resampler.Process(0, input.AsSpan(at, inLen), ref inLen, output.AsSpan(written), ref outLen);
                written += outLen;
            }
            return output.AsSpan(0, written).ToArray();
        }

        [TestMethod]
        public void ResamplersOfTheSameRatesResampleAlike()
        {
            short[] input = Tone(44100, 44100);
            short[] first = Resample(ResamplerFactory.CreateResampler(1, 44100, 48000, 4), input, 48000, 44100);
            short[] second = Resample(ResamplerFactory.CreateResampler(1, 44100, 48000, 4), input, 48000, 44100);
            CollectionAssert.AreEqual(first, second);
            Assert.IsTrue(first.Length > 47000);

            // of another quality, a table of its own
            short[] other = Resample(ResamplerFactory.CreateResampler(1, 44100, 48000, 8), input, 48000, 44100);
            CollectionAssert.AreNotEqual(first, other);
        }

        [TestMethod]
        public void AResamplerOfRatesChangedResamplesAsOneMadeOfThem()
        {
            short[] input = Tone(16000, 16000);
            var changed = ResamplerFactory.CreateResampler(1, 44100, 48000, 4);
            changed.SetRates(16000, 48000);
            changed.ResetMem();
            short[] ofChanged = Resample(changed, input, 48000, 16000);
            short[] ofNew = Resample(ResamplerFactory.CreateResampler(1, 16000, 48000, 4), input, 48000, 16000);
            CollectionAssert.AreEqual(ofNew, ofChanged);

            // and a resampler of the first rates, made after, resamples as before
            short[] tone = Tone(44100, 8820);
            CollectionAssert.AreEqual(
                Resample(ResamplerFactory.CreateResampler(1, 44100, 48000, 4), tone, 48000, 44100),
                Resample(ResamplerFactory.CreateResampler(1, 44100, 48000, 4), tone, 48000, 44100));
        }
    }
}
