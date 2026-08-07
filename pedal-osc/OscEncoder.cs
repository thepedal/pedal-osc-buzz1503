// OscEncoder.cs — part of Pedal OSC
// Copyright (C) 2026 thepedal
//
// This program is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version.
//
// This program is distributed in the hope that it will be useful, but WITHOUT ANY
// WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License along with
// this program. If not, see <https://www.gnu.org/licenses/>.
//
// -- Buzz 1503 port note ---------------------------------------------------
// De-Span'd for native Buzz's .NET Framework 4.x host. The original targeted
// net10 and used System.Buffers.Binary + Span<T>/stackalloc; on net48 those pull
// in the System.Memory package, which means extra dependency DLLs beside the
// machine in gear\effects — and native Buzz's CLR host resolves such siblings
// unreliably. This version uses only mscorlib byte[] primitives so the machine
// stays a SINGLE DLL. The emitted bytes are identical: big-endian IEEE-754
// float32 and big-endian int32, verified byte-for-byte against the intrinsic.

using System;
using System.Collections.Generic;
using System.Text;

namespace WDE.PedalOsc
{
    /// <summary>
    /// Minimal OSC 1.0 encoder (messages + bundles). Hand-rolled on purpose: the whole format
    /// is ~60 lines, and avoiding a NuGet OSC package keeps the deployed machine to a single
    /// .dll (no extra dependency dll in the gear\effects folder).
    ///
    /// An OSC message is three parts, each padded to a 4-byte boundary:
    ///   1. Address pattern  - ASCII, null-terminated, null-padded to a multiple of 4.
    ///   2. Type-tag string  - ',' then one tag char per arg ('f'=float32), null-term, padded.
    ///   3. Arguments        - each 'f' is a big-endian (network order) IEEE-754 float32.
    ///
    /// An OSC bundle is: "#bundle" OSC-string, a 64-bit time tag, then for each element a
    /// big-endian int32 length followed by that element's bytes.
    /// </summary>
    public static class OscEncoder
    {
        /// <summary>Encode a message carrying a single float32 (e.g. "/rebuzz/rms", 0.42f).</summary>
        public static byte[] EncodeFloat(string address, float value)
            => EncodeFloats(address, new[] { value });

        /// <summary>Encode a message carrying N float32 args.</summary>
        public static byte[] EncodeFloats(string address, float[] args)
        {
            var buf = new List<byte>(32);
            WriteMessage(buf, address, args);
            return buf.ToArray();
        }

        /// <summary>
        /// Encode several single-float messages as one OSC bundle. Bundling keeps every value
        /// from the same audio block atomic (no tearing across packets) while still using
        /// per-value addresses, which off-the-shelf OSC tools map to channels natively.
        /// </summary>
        public static byte[] EncodeBundle((string Address, float Value)[] messages)
        {
            var buf = new List<byte>(256);

            WriteOscString(buf, "#bundle");

            // Time tag: NTP-style 64-bit. The special value 1 means "immediately".
            for (int i = 0; i < 7; i++) buf.Add(0);
            buf.Add(1);

            var element = new List<byte>(32);
            var one = new float[1];

            foreach (var (address, value) in messages)
            {
                element.Clear();
                one[0] = value;
                WriteMessage(element, address, one);

                WriteInt32BigEndian(buf, element.Count);
                buf.AddRange(element);
            }

            return buf.ToArray();
        }

        // ------------------------------------------------------------------
        static void WriteMessage(List<byte> buf, string address, float[] args)
        {
            WriteOscString(buf, address);

            // Type-tag string: ',' + one 'f' per arg.
            var tag = new StringBuilder(1 + args.Length);
            tag.Append(',');
            for (int i = 0; i < args.Length; i++) tag.Append('f');
            WriteOscString(buf, tag.ToString());

            for (int i = 0; i < args.Length; i++)
                WriteSingleBigEndian(buf, args[i]);
        }

        /// <summary>
        /// Write an OSC-string: ASCII bytes, at least one null terminator, then pad with nulls
        /// to the next 4-byte boundary. Every prior element is already 4-aligned, so the
        /// running count is a valid offset to align against.
        /// </summary>
        static void WriteOscString(List<byte> buf, string s)
        {
            int start = buf.Count;
            for (int i = 0; i < s.Length; i++)
                buf.Add((byte)s[i]);             // OSC addresses/tags are 7-bit ASCII
            buf.Add(0);                          // mandatory null terminator
            while ((buf.Count - start) % 4 != 0) buf.Add(0);
        }

        // -- big-endian primitives (net48-portable substitutes for BinaryPrimitives) --

        /// <summary>Append a 32-bit int in network (big-endian) byte order.</summary>
        static void WriteInt32BigEndian(List<byte> buf, int v)
        {
            buf.Add((byte)(v >> 24));
            buf.Add((byte)(v >> 16));
            buf.Add((byte)(v >> 8));
            buf.Add((byte)v);
        }

        /// <summary>
        /// Append an IEEE-754 float32 in network (big-endian) byte order. Reinterprets the
        /// float's raw bits via BitConverter and orders them big-endian regardless of host
        /// endianness. Verified byte-identical to BinaryPrimitives.WriteSingleBigEndian.
        /// </summary>
        static void WriteSingleBigEndian(List<byte> buf, float f)
        {
            byte[] b = BitConverter.GetBytes(f);   // host byte order (little-endian on x86)
            if (BitConverter.IsLittleEndian)
            {
                buf.Add(b[3]); buf.Add(b[2]); buf.Add(b[1]); buf.Add(b[0]);
            }
            else
            {
                buf.Add(b[0]); buf.Add(b[1]); buf.Add(b[2]); buf.Add(b[3]);
            }
        }
    }
}
