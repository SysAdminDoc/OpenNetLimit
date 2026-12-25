using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenNetLimit.Engine.Interception;
using Xunit;

namespace SharpDivert
{
    // Retains namespace existence for untouched test files carrying a legacy `using SharpDivert;` directive.
    internal static class LegacyNamespaceShim { }
}

namespace OpenNetLimit.Tests
{
    public sealed class WinDivertNativeBindingTests
    {
        [Fact]
        public void WinDivertStructs_MatchNative22AbiLayout()
        {
            Assert.Equal(80, Unsafe.SizeOf<WinDivertAddress>());
            Assert.Equal(16, Unsafe.SizeOf<IPv6Addr>());
            Assert.Equal(8, Unsafe.SizeOf<WinDivertDataNetwork>());
            Assert.True(Unsafe.SizeOf<WinDivertDataFlow>() <= 64);
            Assert.True(Unsafe.SizeOf<WinDivertDataSocket>() <= 64);
            Assert.True(Unsafe.SizeOf<WinDivertDataReflect>() <= 64);

            // Verify individual field offsets match WinDivert 2.2 C ABI structs.
            Assert.Equal(0, Marshal.OffsetOf<WinDivertDataFlow>(nameof(WinDivertDataFlow.EndpointId)).ToInt32());
            Assert.Equal(8, Marshal.OffsetOf<WinDivertDataFlow>(nameof(WinDivertDataFlow.ParentEndpointId)).ToInt32());
            Assert.Equal(16, Marshal.OffsetOf<WinDivertDataFlow>(nameof(WinDivertDataFlow.ProcessId)).ToInt32());
            Assert.Equal(20, Marshal.OffsetOf<WinDivertDataFlow>(nameof(WinDivertDataFlow.LocalAddr)).ToInt32());
            Assert.Equal(36, Marshal.OffsetOf<WinDivertDataFlow>(nameof(WinDivertDataFlow.RemoteAddr)).ToInt32());
            Assert.Equal(52, Marshal.OffsetOf<WinDivertDataFlow>(nameof(WinDivertDataFlow.LocalPort)).ToInt32());
            Assert.Equal(54, Marshal.OffsetOf<WinDivertDataFlow>(nameof(WinDivertDataFlow.RemotePort)).ToInt32());
            Assert.Equal(56, Marshal.OffsetOf<WinDivertDataFlow>(nameof(WinDivertDataFlow.Protocol)).ToInt32());

            Assert.Equal(16, Marshal.OffsetOf<WinDivertDataSocket>(nameof(WinDivertDataSocket.ProcessId)).ToInt32());
            Assert.Equal(20, Marshal.OffsetOf<WinDivertDataSocket>(nameof(WinDivertDataSocket.LocalAddr)).ToInt32());
            Assert.Equal(36, Marshal.OffsetOf<WinDivertDataSocket>(nameof(WinDivertDataSocket.RemoteAddr)).ToInt32());
            Assert.Equal(52, Marshal.OffsetOf<WinDivertDataSocket>(nameof(WinDivertDataSocket.LocalPort)).ToInt32());
            Assert.Equal(54, Marshal.OffsetOf<WinDivertDataSocket>(nameof(WinDivertDataSocket.RemotePort)).ToInt32());
            Assert.Equal(56, Marshal.OffsetOf<WinDivertDataSocket>(nameof(WinDivertDataSocket.Protocol)).ToInt32());

            Assert.Equal(0, Marshal.OffsetOf<WinDivertDataReflect>(nameof(WinDivertDataReflect.Timestamp)).ToInt32());
            Assert.Equal(8, Marshal.OffsetOf<WinDivertDataReflect>(nameof(WinDivertDataReflect.ProcessId)).ToInt32());
            Assert.Equal(12, Marshal.OffsetOf<WinDivertDataReflect>(nameof(WinDivertDataReflect.Layer)).ToInt32());
            Assert.Equal(16, Marshal.OffsetOf<WinDivertDataReflect>(nameof(WinDivertDataReflect.Flags)).ToInt32());
            Assert.Equal(24, Marshal.OffsetOf<WinDivertDataReflect>(nameof(WinDivertDataReflect.Priority)).ToInt32());

            Assert.Throws<ArgumentNullException>(() =>
                new WinDivert(null!, WinDivert.Layer.Network, 0, WinDivert.Flag.Sniff));

            // Verify field offsets inside WinDivertAddress match WinDivert 2.2 WINDIVERT_ADDRESS.
            Assert.Equal(0, Marshal.OffsetOf<WinDivertAddress>(nameof(WinDivertAddress.Timestamp)).ToInt32());
            Assert.Equal(16, Marshal.OffsetOf<WinDivertAddress>(nameof(WinDivertAddress.Network)).ToInt32());
            Assert.Equal(16, Marshal.OffsetOf<WinDivertAddress>(nameof(WinDivertAddress.Flow)).ToInt32());
            Assert.Equal(16, Marshal.OffsetOf<WinDivertAddress>(nameof(WinDivertAddress.Socket)).ToInt32());
            Assert.Equal(16, Marshal.OffsetOf<WinDivertAddress>(nameof(WinDivertAddress.Reflect)).ToInt32());

            // Verify bitflag positions at byte offset 10 match WinDivert 2.2 exactly.
            AssertFlagBit(0x01);
            AssertFlagBit(0x02);
            AssertFlagBit(0x04);
            AssertFlagBit(0x08);
            AssertFlagBit(0x10);
            AssertFlagBit(0x20);
            AssertFlagBit(0x40);
            AssertFlagBit(0x80);

            // Verify Layer (offset 8) and Event (offset 9) round-trip independently of flags.
            WinDivertAddress addr = default;
            addr.Layer = WinDivert.Layer.Flow;
            addr.Event = WinDivert.Event.FlowDeleted;
            addr.Outbound = true;
            addr.IPv6 = true;
            var raw = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref addr, 1));
            Assert.Equal((byte)WinDivert.Layer.Flow, raw[8]);
            Assert.Equal((byte)WinDivert.Event.FlowDeleted, raw[9]);
            Assert.Equal(0x12, raw[10]);
            Assert.Equal(WinDivert.Layer.Flow, addr.Layer);
            Assert.Equal(WinDivert.Event.FlowDeleted, addr.Event);
            Assert.True(addr.Outbound);
            Assert.True(addr.IPv6);
            Assert.False(addr.Loopback);
        }

        [Fact]
        public void NativeLibraryImport_ParsesIPv6AddressesAndRejectsInvalidFilter()
        {
            // Calls native WinDivert.dll WinDivertHelperParseIPv6Address via [LibraryImport].
            var mapped = IPv6Addr.Parse("::ffff:192.168.1.27");
            Assert.Equal("192.168.1.27", FlowAddress.ToIPAddress(mapped).ToString());

            var v6 = IPv6Addr.Parse("2001:db8::42");
            Assert.Equal("2001:db8::42", FlowAddress.ToIPAddress(v6).ToString());

            Assert.Throws<FormatException>(() => IPv6Addr.Parse("not-an-ip-address"));

            // Invalid filter string fails in WinDivertOpen before touching the driver (ERROR_INVALID_PARAMETER = 87).
            var ex = Assert.Throws<WinDivertException>(() =>
                new WinDivert("invalid_filter_keyword == 1", WinDivert.Layer.Network, 0, WinDivert.Flag.Sniff));
            Assert.Equal("WinDivertOpen", ex.WinDivertNativeMethod);
            Assert.Equal(87, ex.NativeErrorCode);
        }

        [Theory]
        // Address renewals, both ways, on IPv4 and IPv6.
        [InlineData(68, 67, false)]
        [InlineData(67, 68, false)]
        [InlineData(546, 547, false)]
        [InlineData(547, 546, false)]
        // A relay talks to the server from the server's own port.
        [InlineData(67, 67, false)]
        // A VPN server on one of those ports isn't DHCP.
        [InlineData(50000, 67, true)]
        [InlineData(67, 50000, true)]
        [InlineData(40000, 68, true)]
        [InlineData(40000, 546, true)]
        [InlineData(547, 50000, true)]
        [InlineData(50000, 53, true)]
        [InlineData(443, 50000, true)]
        public void PacketFilter_LeavesOnlyDhcpOut_OnBothPacketLayers(int from, int to, bool taken)
        {
            var source = IPAddress.Parse("10.0.0.1");
            var destination = IPAddress.Parse("10.0.0.2");
            var udp = WinDivertInterceptorTests.Ipv4Udp(source, (ushort)from, destination, (ushort)to, new byte[300]);
            var tcp = WinDivertInterceptorTests.Ipv4Tcp(source, (ushort)from, destination, (ushort)to, 300);

            foreach (var layer in new[] { WinDivert.Layer.Network, WinDivert.Layer.NetworkForward })
            {
                Assert.Equal(taken, Takes(udp, layer));
                Assert.True(Takes(tcp, layer));
            }
        }

        /// <summary>What WinDivert itself makes of the filter, without the driver.</summary>
        private static bool Takes(byte[] packet, WinDivert.Layer layer)
        {
            var addr = new WinDivertAddress { Layer = layer };
            bool taken = WinDivertHelperEvalFilter(WinDivertInterceptor.PacketFilter, packet, (uint)packet.Length, addr);
            // It also says no for a filter it can't read.
            Assert.Equal(0, taken ? 0 : Marshal.GetLastPInvokeError());
            return taken;
        }

        [DllImport("WinDivert.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern bool WinDivertHelperEvalFilter(string filter, byte[] packet, uint packetLength,
            in WinDivertAddress addr);

        private static void AssertFlagBit(byte expectedMask)
        {
            WinDivertAddress addr = default;
            switch (expectedMask)
            {
                case 0x01: addr.Sniffed = true; Assert.True(addr.Sniffed); break;
                case 0x02: addr.Outbound = true; Assert.True(addr.Outbound); break;
                case 0x04: addr.Loopback = true; Assert.True(addr.Loopback); break;
                case 0x08: addr.Impostor = true; Assert.True(addr.Impostor); break;
                case 0x10: addr.IPv6 = true; Assert.True(addr.IPv6); break;
                case 0x20: addr.IPChecksum = true; Assert.True(addr.IPChecksum); break;
                case 0x40: addr.TCPChecksum = true; Assert.True(addr.TCPChecksum); break;
                case 0x80: addr.UDPChecksum = true; Assert.True(addr.UDPChecksum); break;
            }
            var raw = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref addr, 1));
            Assert.Equal(expectedMask, raw[10]);

            // Clearing bit returns offset 10 to 0.
            switch (expectedMask)
            {
                case 0x01: addr.Sniffed = false; break;
                case 0x02: addr.Outbound = false; break;
                case 0x04: addr.Loopback = false; break;
                case 0x08: addr.Impostor = false; break;
                case 0x10: addr.IPv6 = false; break;
                case 0x20: addr.IPChecksum = false; break;
                case 0x40: addr.TCPChecksum = false; break;
                case 0x80: addr.UDPChecksum = false; break;
            }
            Assert.Equal(0, raw[10]);
        }
    }
}
