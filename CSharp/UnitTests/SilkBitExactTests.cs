using Concentus.Enums;
using Concentus.Structs;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace UnitTests
{
    /// <summary>
    /// The packets of the SILK encoder and the audio of its decoder, against hashes taken from the scalar code:
    /// an optimization must not change a single bit. They need neither the native library nor sample files.
    /// </summary>
    [TestClass]
    public class SilkBitExactTests
    {
        [DataTestMethod]
        [DataRow(8000, 1, 10, 16000, "CB-A7-70-66-BE-CD-6D-1A")]
        [DataRow(12000, 1, 8, 18000, "26-E5-34-E4-9D-50-5E-C4")]
        [DataRow(16000, 1, 10, 24000, "6C-1F-52-3D-0E-F1-F8-29")]
        [DataRow(16000, 1, 6, 24000, "9D-3F-DF-EA-A4-35-DD-05")]
        [DataRow(16000, 1, 3, 24000, "BD-A9-D8-67-05-3B-68-3F")]
        [DataRow(16000, 1, 0, 24000, "C2-26-A0-C7-FD-BD-21-B7")]
        [DataRow(16000, 2, 10, 40000, "B4-0A-B5-A0-A6-AD-90-BE")]
        public void TestSilkBitExact(int sampleRate, int channels, int complexity, int bitrate, string expected)
        {
            int frameSize = sampleRate / 50;
#pragma warning disable CS0618 // The managed codec, also where the native one is available
            OpusEncoder encoder = new OpusEncoder(sampleRate, channels, OpusApplication.OPUS_APPLICATION_VOIP)
            {
                ForceMode = OpusMode.MODE_SILK_ONLY,
                EnableAnalysis = false,
                Complexity = complexity,
                Bitrate = bitrate
            };
            OpusDecoder decoder = new OpusDecoder(sampleRate, channels);
#pragma warning restore CS0618
            short[] input = new short[frameSize * channels];
            short[] output = new short[frameSize * channels];
            byte[] packet = new byte[1275];
            uint noise = 1;
            int phase = 0;

            using (IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                for (int frame = 0; frame < 200; frame++)
                {
                    // A buzz whose pitch and loudness change, with some noise: integers only, the same on every processor
                    int pitch = 100 + frame % 50 * 4;
                    int loudness = frame % 40 < 30 ? (frame % 10 + 1) * 3 : 0;
                    for (int i = 0; i < frameSize; i++)
                    {
                        phase = (phase + (pitch << 16) / sampleRate) & 0xFFFF;
                        for (int c = 0; c < channels; c++)
                        {
                            noise = noise * 1664525 + 1013904223;
                            int buzz = phase < 8192 ? phase / 8 : (8192 - phase) / 56;
                            input[i * channels + c] = (short)Math.Max(-32768, Math.Min(32767, buzz * loudness / (c + 1) + (int)(noise >> 24) - 128));
                        }
                    }

                    int length = encoder.Encode(input.AsSpan(), frameSize, packet.AsSpan(), packet.Length);
                    hash.AppendData(packet, 0, length);

                    // Some packets are lost
                    bool lost = frame % 20 == 19;
                    Assert.AreEqual(frameSize, decoder.Decode(lost ? ReadOnlySpan<byte>.Empty : packet.AsSpan(0, length), output.AsSpan(), frameSize, false));
                    hash.AppendData(MemoryMarshal.AsBytes<short>(output));
                }

                Assert.AreEqual(expected, BitConverter.ToString(hash.GetHashAndReset(), 0, 8));
            }
        }
    }
}
