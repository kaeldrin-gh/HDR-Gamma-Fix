using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using SystemTrayApp;

namespace HDRGammaFix.Tests
{
    public class Mhc2ProfileTests
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct PROFILE
        {
            public uint dwType;
            public IntPtr pProfileData;
            public uint cbDataSize;
        }

        [DllImport("mscms.dll", SetLastError = true)]
        private static extern IntPtr OpenColorProfileW(ref PROFILE pProfile, uint dwDesiredAccess, uint dwShareMode, uint dwCreationMode);

        [DllImport("mscms.dll", SetLastError = true)]
        private static extern bool IsColorProfileValid(IntPtr hProfile, out bool pbValid);

        [DllImport("mscms.dll", SetLastError = true)]
        private static extern bool CloseColorProfile(IntPtr hProfile);

        private static void AssertValidWithWindowsMscms(byte[] iccBytes)
        {
            IntPtr mem = Marshal.AllocHGlobal(iccBytes.Length);
            try
            {
                Marshal.Copy(iccBytes, 0, mem, iccBytes.Length);
                var profile = new PROFILE
                {
                    dwType = 2, // PROFILE_MEMBUFFER
                    pProfileData = mem,
                    cbDataSize = (uint)iccBytes.Length
                };
                IntPtr hProfile = OpenColorProfileW(ref profile, 1, 1, 3);
                Assert.True(hProfile != IntPtr.Zero, $"OpenColorProfileW failed with Win32 error {Marshal.GetLastWin32Error()}");
                try
                {
                    Assert.True(IsColorProfileValid(hProfile, out bool valid) && valid, "IsColorProfileValid returned false");
                }
                finally
                {
                    CloseColorProfile(hProfile);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(mem);
            }
        }

        [Fact]
        public void BuildMhc2IccProfile_FromScratch_IsValidIccV4WithSf32Luts()
        {
            double[] lut = LutGenerator.GenerateNormalizedLut(300, 0, 2.2, LutMethod.Nvidia, 1024);
            byte[] icc = Mhc2ProfileManager.BuildMhc2IccProfile(null, lut, lut, lut, "HDR Gamma Fix Test");

            Assert.Equal((uint)icc.Length, BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(0, 4)));
            Assert.Equal("acsp", Encoding.ASCII.GetString(icc, 36, 4));

            int tagCount = (int)BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(128, 4));
            bool foundMhc2 = false;
            for (int i = 0; i < tagCount; i++)
            {
                int entry = 132 + i * 12;
                string sig = Encoding.ASCII.GetString(icc, entry, 4);
                int off = (int)BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(entry + 4, 4));
                Assert.Equal(0, off % 4, $"Tag {sig} offset {off} is not 4-byte aligned");
                if (sig == "MHC2")
                {
                    foundMhc2 = true;
                    Assert.Equal("MHC2", Encoding.ASCII.GetString(icc, off, 4));
                    Assert.Equal(1024u, BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(off + 8, 4)));
                    double minL = BinaryPrimitives.ReadInt32BigEndian(icc.AsSpan(off + 12, 4)) / 65536.0;
                    double maxL = BinaryPrimitives.ReadInt32BigEndian(icc.AsSpan(off + 16, 4)) / 65536.0;
                    Assert.Near(0.0, minL, 1e-4);
                    Assert.Near(1000.0, maxL, 1e-4);
                    int rOff = (int)BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(off + 24, 4));
                    Assert.Equal("sf32", Encoding.ASCII.GetString(icc, off + rOff, 4));
                    double first = BinaryPrimitives.ReadInt32BigEndian(icc.AsSpan(off + rOff + 8, 4)) / 65536.0;
                    double last = BinaryPrimitives.ReadInt32BigEndian(icc.AsSpan(off + rOff + 8 + 1023 * 4, 4)) / 65536.0;
                    Assert.Near(0.0, first, 1e-4);
                    Assert.Near(1.0, last, 1e-4);
                }
            }

            Assert.True(foundMhc2, "MHC2 tag missing from generated ICC");
            AssertValidWithWindowsMscms(icc);
        }

        [Fact]
        public void BuildMhc2IccProfile_CloningBaseProfile_PreservesLuminanceAndComposesLut()
        {
            // First build a synthetic base profile with custom luminance (0.05..1450 nits) and a non-identity LUT.
            double[] baseLut = new double[256];
            for (int i = 0; i < 256; i++)
            {
                baseLut[i] = Math.Pow(i / 255.0, 1.1); // mild power curve
            }
            byte[] baseIcc = Mhc2ProfileManager.BuildMhc2IccProfile(null, baseLut, baseLut, baseLut, "Base Calibration");

            // Patch baseIcc's MHC2 min/max luminance to 0.05 and 1450 nits to simulate Windows HDR Calibration.
            int tagCount = (int)BinaryPrimitives.ReadUInt32BigEndian(baseIcc.AsSpan(128, 4));
            for (int i = 0; i < tagCount; i++)
            {
                int entry = 132 + i * 12;
                if (Encoding.ASCII.GetString(baseIcc, entry, 4) == "MHC2")
                {
                    int off = (int)BinaryPrimitives.ReadUInt32BigEndian(baseIcc.AsSpan(entry + 4, 4));
                    BinaryPrimitives.WriteInt32BigEndian(baseIcc.AsSpan(off + 12, 4), (int)Math.Round(0.05 * 65536.0));
                    BinaryPrimitives.WriteInt32BigEndian(baseIcc.AsSpan(off + 16, 4), (int)Math.Round(1450.0 * 65536.0));
                }
            }

            double[] gammaLut = LutGenerator.GenerateNormalizedLut(240, 0, 2.2, LutMethod.Nvidia, 1024);
            byte[] cloned = Mhc2ProfileManager.BuildMhc2IccProfile(baseIcc, gammaLut, gammaLut, gammaLut, "Cloned HDR Gamma Fix");

            // Verify preserved luminance and composed LUT at midpoint (x=0.5 -> baseLut(gammaLut(0.5))).
            int clonedTagCount = (int)BinaryPrimitives.ReadUInt32BigEndian(cloned.AsSpan(128, 4));
            bool checkedMhc2 = false;
            for (int i = 0; i < clonedTagCount; i++)
            {
                int entry = 132 + i * 12;
                if (Encoding.ASCII.GetString(cloned, entry, 4) == "MHC2")
                {
                    checkedMhc2 = true;
                    int off = (int)BinaryPrimitives.ReadUInt32BigEndian(cloned.AsSpan(entry + 4, 4));
                    double minL = BinaryPrimitives.ReadInt32BigEndian(cloned.AsSpan(off + 12, 4)) / 65536.0;
                    double maxL = BinaryPrimitives.ReadInt32BigEndian(cloned.AsSpan(off + 16, 4)) / 65536.0;
                    Assert.Near(0.05, minL, 0.001);
                    Assert.Near(1450.0, maxL, 0.01);

                    int rOff = (int)BinaryPrimitives.ReadUInt32BigEndian(cloned.AsSpan(off + 24, 4));
                    double actualMid = BinaryPrimitives.ReadInt32BigEndian(cloned.AsSpan(off + rOff + 8 + 512 * 4, 4)) / 65536.0;
                    double expectedMid = Math.Pow(gammaLut[512], 1.1);
                    Assert.Near(expectedMid, actualMid, 1e-3, "Expected composed existingLut(ourLut(x))");
                }
            }

            Assert.True(checkedMhc2);
            AssertValidWithWindowsMscms(cloned);
        }

        [Fact]
        public void BuildMhc2IccProfile_CloningNonMhc2Profile_PreservesLumiPeakNits()
        {
            // Build a standard ICC profile with a 600-nit lumi tag and strip its MHC2 tag.
            double[] dummy = { 0.0, 1.0 };
            byte[] withMhc2 = Mhc2ProfileManager.BuildMhc2IccProfile(null, dummy, dummy, dummy, "Non-MHC2 Base");

            // Strip MHC2 and patch lumi Y to 600 nits.
            int origCount = (int)BinaryPrimitives.ReadUInt32BigEndian(withMhc2.AsSpan(128, 4));
            var keptTags = new System.Collections.Generic.List<(string Sig, byte[] Data)>();
            for (int i = 0; i < origCount; i++)
            {
                int entry = 132 + i * 12;
                string sig = Encoding.ASCII.GetString(withMhc2, entry, 4);
                int off = (int)BinaryPrimitives.ReadUInt32BigEndian(withMhc2.AsSpan(entry + 4, 4));
                int sz = (int)BinaryPrimitives.ReadUInt32BigEndian(withMhc2.AsSpan(entry + 8, 4));
                if (sig == "MHC2") continue;
                byte[] data = withMhc2.AsSpan(off, sz).ToArray();
                if (sig == "lumi" && data.Length >= 20)
                {
                    BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(12, 4), (int)Math.Round(600.0 * 65536.0));
                }
                keptTags.Add((sig, data));
            }

            // Re-serialize minimal non-MHC2 ICC profile.
            int curOff = (132 + keptTags.Count * 12 + 3) & ~3;
            int total = curOff;
            foreach (var (_, data) in keptTags) total = (total + data.Length + 3) & ~3;
            byte[] nonMhc2Base = new byte[total];
            withMhc2.AsSpan(0, 128).CopyTo(nonMhc2Base);
            BinaryPrimitives.WriteUInt32BigEndian(nonMhc2Base.AsSpan(0, 4), (uint)total);
            BinaryPrimitives.WriteUInt32BigEndian(nonMhc2Base.AsSpan(128, 4), (uint)keptTags.Count);
            int writeOff = curOff;
            for (int i = 0; i < keptTags.Count; i++)
            {
                int e = 132 + i * 12;
                Encoding.ASCII.GetBytes(keptTags[i].Sig, nonMhc2Base.AsSpan(e, 4));
                BinaryPrimitives.WriteUInt32BigEndian(nonMhc2Base.AsSpan(e + 4, 4), (uint)writeOff);
                BinaryPrimitives.WriteUInt32BigEndian(nonMhc2Base.AsSpan(e + 8, 4), (uint)keptTags[i].Data.Length);
                keptTags[i].Data.CopyTo(nonMhc2Base, writeOff);
                writeOff = (writeOff + keptTags[i].Data.Length + 3) & ~3;
            }

            double[] lut = LutGenerator.GenerateNormalizedLut(250, 0, 2.2, LutMethod.Nvidia, 1024);
            byte[] result = Mhc2ProfileManager.BuildMhc2IccProfile(nonMhc2Base, lut, lut, lut, "From Non-MHC2");

            int resCount = (int)BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(128, 4));
            bool verified = false;
            for (int i = 0; i < resCount; i++)
            {
                int entry = 132 + i * 12;
                if (Encoding.ASCII.GetString(result, entry, 4) == "MHC2")
                {
                    verified = true;
                    int off = (int)BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(entry + 4, 4));
                    double maxL = BinaryPrimitives.ReadInt32BigEndian(result.AsSpan(off + 16, 4)) / 65536.0;
                    Assert.Near(600.0, maxL, 0.01);
                }
            }
            Assert.True(verified);
            AssertValidWithWindowsMscms(result);
        }

        [Fact]
        public void IsManagedProfile_IdentifiesPrefixCaseInsensitively()
        {
            Assert.True(Mhc2ProfileManager.IsManagedProfile("HDRGammaFix_XMI27B2_a.icm"));
            Assert.True(Mhc2ProfileManager.IsManagedProfile("hdrgammafix_test_b.icm"));
            Assert.False(Mhc2ProfileManager.IsManagedProfile("hdr_1450.icc"));
            Assert.False(Mhc2ProfileManager.IsManagedProfile(null));
            Assert.False(Mhc2ProfileManager.IsManagedProfile(""));
        }
    }
}
