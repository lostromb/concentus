using Concentus.Enums;
using Concentus.Structs;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;

namespace UnitTests
{
    /// <summary>
    /// Packets that only hold the TOC byte, as the encoder sends them for DTX: the decoder has to conceal the frame.
    /// </summary>
    [TestClass]
    public class EmptyFrameTests
    {
        [DataTestMethod]
        [DataRow(16000, 1, OpusMode.MODE_SILK_ONLY)]
        [DataRow(48000, 1, OpusMode.MODE_SILK_ONLY)]
        [DataRow(48000, 2, OpusMode.MODE_SILK_ONLY)]
        [DataRow(48000, 1, OpusMode.MODE_HYBRID)]
        [DataRow(48000, 1, OpusMode.MODE_CELT_ONLY)]
        public void TestDecodePacketWithOnlyToc(int sampleRate, int channels, OpusMode mode)
        {
            int frameSize = sampleRate / 50;
            short[] input = new short[frameSize * channels];
            for (int i = 0; i < input.Length; i++)
            {
                input[i] = (short)((i / channels * 8000 / sampleRate % 40 - 20) * 500);
            }

#pragma warning disable CS0618 // The managed codec, also where the native one is available
            OpusEncoder encoder = new OpusEncoder(sampleRate, channels, OpusApplication.OPUS_APPLICATION_VOIP) { ForceMode = mode, Bitrate = 32000 };
            OpusDecoder decoder = new OpusDecoder(sampleRate, channels);
#pragma warning restore CS0618
            byte[] packet = new byte[1275];
            short[] output = new short[input.Length];
            for (int i = 0; i < 5; i++)
            {
                int length = encoder.Encode(input.AsSpan(), frameSize, packet.AsSpan(), packet.Length);
                Assert.IsTrue(length > 1);
                Assert.AreEqual(frameSize, decoder.Decode(packet.AsSpan(0, length), output.AsSpan(), frameSize, false));
            }

            Assert.AreEqual(frameSize, decoder.Decode(packet.AsSpan(0, 1), output.AsSpan(), frameSize, false));
            Assert.IsTrue(Array.Exists(output, sample => sample != 0), "The frame was not concealed");
        }
    }
}
