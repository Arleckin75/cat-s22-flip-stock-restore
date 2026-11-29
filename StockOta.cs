// Copyright (C) 2026 The CAT S22 Flip AOSP Go project
// SPDX-License-Identifier: Apache-2.0
//
// Rebuilds the stock CAT S22 Flip V30 images from the official V29 (full) and
// V30 (incremental) OTA packages, the way the phone's recovery would apply
// them. Compiled at run time by restore-stock-v30.ps1 with the C# compiler
// that ships with Windows (.NET Framework 4.x, C# 5): nothing to install.
// Every OTA source and target hash is checked; any mismatch stops the run.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CatS22
{
    public static class Log
    {
        public static void Write(string message)
        {
            Console.WriteLine(message);
        }
    }

    public class OtaException : Exception
    {
        public OtaException(string message) : base(message) { }
    }

    internal static class Hex
    {
        public static string Of(byte[] hash)
        {
            StringBuilder sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        public static string Sha1(byte[] data, int offset, int count)
        {
            using (SHA1 sha = SHA1.Create()) return Of(sha.ComputeHash(data, offset, count));
        }

        public static string FileSha256(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = File.OpenRead(path)) return Of(sha.ComputeHash(stream));
        }

        public static string FileSha1(string path)
        {
            using (SHA1 sha = SHA1.Create())
            using (FileStream stream = File.OpenRead(path)) return Of(sha.ComputeHash(stream));
        }
    }

    // Block ranges as written in transfer lists: "N,a0,b0,a1,b1,..." (half-open).
    internal sealed class RangeSet
    {
        public readonly long[] Pairs;
        public readonly long Blocks;

        public RangeSet(string text)
        {
            string[] parts = text.Split(',');
            int count = int.Parse(parts[0]);
            if (count != parts.Length - 1 || count % 2 != 0) throw new OtaException("Invalid block ranges: " + text);
            Pairs = new long[count];
            long blocks = 0;
            for (int i = 0; i < count; i++) Pairs[i] = long.Parse(parts[i + 1]);
            for (int i = 0; i < count; i += 2)
            {
                if (Pairs[i + 1] < Pairs[i]) throw new OtaException("Invalid block range: " + text);
                blocks += Pairs[i + 1] - Pairs[i];
            }
            Blocks = blocks;
        }

        public byte[] Read(FileStream image)
        {
            byte[] buffer = new byte[Blocks * 4096];
            int pos = 0;
            for (int i = 0; i < Pairs.Length; i += 2)
            {
                int length = (int)((Pairs[i + 1] - Pairs[i]) * 4096);
                image.Seek(Pairs[i] * 4096, SeekOrigin.Begin);
                ReadFully(image, buffer, pos, length);
                pos += length;
            }
            return buffer;
        }

        public void Write(FileStream image, byte[] data)
        {
            if (data.LongLength != Blocks * 4096) throw new OtaException("Data size does not match target ranges");
            int pos = 0;
            for (int i = 0; i < Pairs.Length; i += 2)
            {
                int length = (int)((Pairs[i + 1] - Pairs[i]) * 4096);
                image.Seek(Pairs[i] * 4096, SeekOrigin.Begin);
                image.Write(data, pos, length);
                pos += length;
            }
        }

        // Places consecutive 4096-byte blocks of 'source' at these block
        // positions inside 'buffer' (used for source buffer maps).
        public void Scatter(byte[] source, byte[] buffer)
        {
            int pos = 0;
            for (int i = 0; i < Pairs.Length; i += 2)
            {
                int length = (int)((Pairs[i + 1] - Pairs[i]) * 4096);
                Buffer.BlockCopy(source, pos, buffer, (int)(Pairs[i] * 4096), length);
                pos += length;
            }
        }

        public static void ReadFully(Stream stream, byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                int n = stream.Read(buffer, offset, count);
                if (n <= 0) throw new OtaException("Unexpected end of data");
                offset += n;
                count -= n;
            }
        }
    }

    // zlib from the .NET Framework (clrcompression.dll, ships with Windows).
    // Its deflate output matches reference zlib bit for bit, which imgdiff
    // patches require when they re-compress a deflate chunk.
    internal static class Zlib
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct ZStream
        {
            public IntPtr next_in; public uint avail_in; public uint total_in;
            public IntPtr next_out; public uint avail_out; public uint total_out;
            public IntPtr msg; public IntPtr state;
            public IntPtr zalloc; public IntPtr zfree; public IntPtr opaque;
            public int data_type; public uint adler; public uint reserved;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string path);

        [DllImport("clrcompression.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int deflateInit2_(ref ZStream s, int level, int method, int windowBits, int memLevel,
            int strategy, [MarshalAs(UnmanagedType.LPStr)] string version, int size);

        [DllImport("clrcompression.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int deflate(ref ZStream s, int flush);

        [DllImport("clrcompression.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int deflateEnd(ref ZStream s);

        static Zlib()
        {
            string path = Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "clrcompression.dll");
            if (LoadLibrary(path) == IntPtr.Zero) throw new OtaException("Cannot load " + path);
        }

        public static byte[] Deflate(byte[] data, int level, int method, int windowBits, int memLevel, int strategy)
        {
            ZStream s = new ZStream();
            int r = deflateInit2_(ref s, level, method, windowBits, memLevel, strategy, "1.2.3",
                Marshal.SizeOf(typeof(ZStream)));
            if (r != 0) throw new OtaException("deflateInit2 failed: " + r);
            MemoryStream output = new MemoryStream();
            byte[] chunk = new byte[1 << 20];
            GCHandle hin = GCHandle.Alloc(data, GCHandleType.Pinned);
            GCHandle hout = GCHandle.Alloc(chunk, GCHandleType.Pinned);
            try
            {
                s.next_in = hin.AddrOfPinnedObject();
                s.avail_in = (uint)data.Length;
                while (true)
                {
                    s.next_out = hout.AddrOfPinnedObject();
                    s.avail_out = (uint)chunk.Length;
                    r = deflate(ref s, 4); // Z_FINISH
                    output.Write(chunk, 0, chunk.Length - (int)s.avail_out);
                    if (r == 1) break;      // Z_STREAM_END
                    if (r != 0) throw new OtaException("deflate failed: " + r);
                }
            }
            finally
            {
                deflateEnd(ref s);
                hin.Free();
                hout.Free();
            }
            return output.ToArray();
        }

        public static byte[] InflateRaw(byte[] data, int offset, int count, long expectedLength)
        {
            byte[] result = new byte[expectedLength];
            using (DeflateStream stream = new DeflateStream(new MemoryStream(data, offset, count), CompressionMode.Decompress))
            {
                RangeSet.ReadFully(stream, result, 0, result.Length);
            }
            return result;
        }
    }

    // bzip2 decompressor (used by BSDIFF40 patches). Written for this project
    // from the bzip2 format: Huffman/MTF/RLE2 stage, inverse BWT, RLE1.
    internal static class BZip2
    {
        private sealed class Bits
        {
            private readonly byte[] data;
            private int pos;
            private readonly int end;
            private uint buffer;
            private int count;

            public Bits(byte[] data, int offset, int length)
            {
                this.data = data;
                pos = offset;
                end = offset + length;
            }

            public int Read(int n)
            {
                while (count < n)
                {
                    if (pos >= end) throw new OtaException("bzip2: unexpected end of stream");
                    buffer = (buffer << 8) | data[pos++];
                    count += 8;
                }
                count -= n;
                return (int)((buffer >> count) & ((1u << n) - 1));
            }
        }

        private const int MaxCodeLength = 20;

        public static byte[] Decompress(byte[] data, int offset, int length)
        {
            Bits bits = new Bits(data, offset, length);
            if (bits.Read(8) != 'B' || bits.Read(8) != 'Z' || bits.Read(8) != 'h')
                throw new OtaException("bzip2: bad header");
            int level = bits.Read(8) - '0';
            if (level < 1 || level > 9) throw new OtaException("bzip2: bad block size");
            int blockMax = level * 100000;
            int[] tt = new int[blockMax];
            MemoryStream output = new MemoryStream();

            while (true)
            {
                long high = bits.Read(24);
                long low = bits.Read(24);
                long magic = (high << 24) + low;
                if (magic == 0x177245385090L)
                {
                    bits.Read(32);
                    break;
                }
                if (magic != 0x314159265359L) throw new OtaException("bzip2: bad block magic");
                bits.Read(32); // block CRC (the OTA hashes check the result)
                if (bits.Read(1) != 0) throw new OtaException("bzip2: randomised blocks are not supported");
                int origPtr = bits.Read(24);

                byte[] seqToUnseq = new byte[256];
                int inUse = 0;
                int used16 = bits.Read(16);
                for (int i = 0; i < 16; i++)
                {
                    if ((used16 & (0x8000 >> i)) == 0) continue;
                    int used = bits.Read(16);
                    for (int j = 0; j < 16; j++)
                        if ((used & (0x8000 >> j)) != 0) seqToUnseq[inUse++] = (byte)(i * 16 + j);
                }
                if (inUse == 0) throw new OtaException("bzip2: empty symbol map");
                int alphaSize = inUse + 2;

                int groups = bits.Read(3);
                if (groups < 2 || groups > 6) throw new OtaException("bzip2: bad group count");
                int selectorCount = bits.Read(15);
                if (selectorCount < 1) throw new OtaException("bzip2: bad selector count");
                byte[] order = new byte[groups];
                for (int i = 0; i < groups; i++) order[i] = (byte)i;
                byte[] selectors = new byte[selectorCount];
                for (int i = 0; i < selectorCount; i++)
                {
                    int j = 0;
                    while (bits.Read(1) == 1)
                    {
                        j++;
                        if (j >= groups) throw new OtaException("bzip2: bad selector");
                    }
                    byte value = order[j];
                    for (; j > 0; j--) order[j] = order[j - 1];
                    order[0] = value;
                    selectors[i] = value;
                }

                int[][] limit = new int[groups][];
                int[][] baseValue = new int[groups][];
                int[][] perm = new int[groups][];
                int[] minLength = new int[groups];
                for (int t = 0; t < groups; t++)
                {
                    int[] lengths = new int[alphaSize];
                    int current = bits.Read(5);
                    for (int i = 0; i < alphaSize; i++)
                    {
                        while (true)
                        {
                            if (current < 1 || current > MaxCodeLength) throw new OtaException("bzip2: bad code length");
                            if (bits.Read(1) == 0) break;
                            if (bits.Read(1) == 0) current++; else current--;
                        }
                        lengths[i] = current;
                    }
                    BuildTable(lengths, alphaSize, out limit[t], out baseValue[t], out perm[t], out minLength[t]);
                }

                byte[] mtf = new byte[256];
                for (int i = 0; i < 256; i++) mtf[i] = (byte)i;
                int[] counts = new int[256];
                int blockLength = 0;
                int endOfBlock = inUse + 1;
                int groupIndex = -1;
                int groupRemaining = 0;
                int run = 0;
                int runWeight = 1;
                bool inRun = false;

                while (true)
                {
                    if (groupRemaining == 0)
                    {
                        groupIndex++;
                        if (groupIndex >= selectorCount) throw new OtaException("bzip2: selectors exhausted");
                        groupRemaining = 50;
                    }
                    groupRemaining--;
                    int g = selectors[groupIndex];
                    int[] lim = limit[g];
                    int n = minLength[g];
                    int code = bits.Read(n);
                    while (n <= MaxCodeLength && code > lim[n])
                    {
                        n++;
                        code = (code << 1) | bits.Read(1);
                    }
                    if (n > MaxCodeLength) throw new OtaException("bzip2: bad Huffman code");
                    int index = code - baseValue[g][n];
                    if (index < 0 || index >= alphaSize) throw new OtaException("bzip2: bad Huffman code");
                    int symbol = perm[g][index];

                    if (symbol == 0 || symbol == 1) // RUNA / RUNB
                    {
                        if (!inRun)
                        {
                            inRun = true;
                            run = 0;
                            runWeight = 1;
                        }
                        run += (symbol + 1) * runWeight;
                        runWeight <<= 1;
                        if (run > blockMax) throw new OtaException("bzip2: run too long");
                        continue;
                    }
                    if (inRun)
                    {
                        inRun = false;
                        byte value = seqToUnseq[mtf[0]];
                        if (blockLength + run > blockMax) throw new OtaException("bzip2: block overflow");
                        counts[value] += run;
                        for (int i = 0; i < run; i++) tt[blockLength++] = value;
                    }
                    if (symbol == endOfBlock) break;
                    int position = symbol - 1;
                    if (position >= inUse) throw new OtaException("bzip2: bad MTF index");
                    byte moved = mtf[position];
                    for (int i = position; i > 0; i--) mtf[i] = mtf[i - 1];
                    mtf[0] = moved;
                    byte literal = seqToUnseq[moved];
                    if (blockLength >= blockMax) throw new OtaException("bzip2: block overflow");
                    counts[literal]++;
                    tt[blockLength++] = literal;
                }
                if (origPtr >= blockLength) throw new OtaException("bzip2: bad origin pointer");

                int[] start = new int[256];
                int sum = 0;
                for (int i = 0; i < 256; i++)
                {
                    start[i] = sum;
                    sum += counts[i];
                }
                for (int i = 0; i < blockLength; i++)
                {
                    int value = tt[i] & 0xff;
                    tt[start[value]] |= i << 8;
                    start[value]++;
                }

                int next = tt[origPtr] >> 8;
                int last = -1;
                int same = 0;
                for (int k = 0; k < blockLength; k++)
                {
                    int entry = tt[next];
                    int value = entry & 0xff;
                    next = entry >> 8;
                    if (same == 4)
                    {
                        for (int i = 0; i < value; i++) output.WriteByte((byte)last);
                        same = 0;
                        last = -1;
                        continue;
                    }
                    if (value == last) same++;
                    else
                    {
                        last = value;
                        same = 1;
                    }
                    output.WriteByte((byte)value);
                }
            }
            return output.ToArray();
        }

        private static void BuildTable(int[] lengths, int alphaSize, out int[] limit, out int[] baseValue,
            out int[] perm, out int minLength)
        {
            int minLen = 32, maxLen = 0;
            for (int i = 0; i < alphaSize; i++)
            {
                if (lengths[i] > maxLen) maxLen = lengths[i];
                if (lengths[i] < minLen) minLen = lengths[i];
            }
            perm = new int[alphaSize];
            int pp = 0;
            for (int len = minLen; len <= maxLen; len++)
                for (int j = 0; j < alphaSize; j++)
                    if (lengths[j] == len) perm[pp++] = j;

            int[] counts = new int[MaxCodeLength + 2];
            for (int i = 0; i < alphaSize; i++) counts[lengths[i]]++;
            limit = new int[MaxCodeLength + 1];
            baseValue = new int[MaxCodeLength + 2];
            for (int i = 0; i <= MaxCodeLength; i++) limit[i] = -1;
            int code = 0, index = 0;
            for (int len = minLen; len <= maxLen; len++)
            {
                // Codes of this length are code .. code + counts[len] - 1; their
                // permutation entries start at 'index'.
                baseValue[len] = code - index;
                code += counts[len];
                index += counts[len];
                limit[len] = code - 1;
                code <<= 1;
            }
            minLength = minLen;
        }
    }

    // BSDIFF40 patches (bsdiff 4.x format, bzip2-compressed blocks).
    internal static class BsPatch
    {
        private static long OffTin(byte[] b, long i)
        {
            long y = b[i + 7] & 0x7f;
            for (int k = 6; k >= 0; k--) y = y * 256 + b[i + k];
            return (b[i + 7] & 0x80) != 0 ? -y : y;
        }

        public static byte[] Apply(byte[] old, long oldOffset, long oldLength, byte[] patch, long patchOffset, long patchEnd)
        {
            if (Encoding.ASCII.GetString(patch, (int)patchOffset, 8) != "BSDIFF40") throw new OtaException("Not a BSDIFF40 patch");
            long ctrlLength = OffTin(patch, patchOffset + 8);
            long diffLength = OffTin(patch, patchOffset + 16);
            long newSize = OffTin(patch, patchOffset + 24);
            long ctrlStart = patchOffset + 32;
            long diffStart = ctrlStart + ctrlLength;
            long extraStart = diffStart + diffLength;
            if (ctrlLength < 0 || diffLength < 0 || newSize < 0 || extraStart > patchEnd) throw new OtaException("Corrupt bsdiff header");
            byte[] ctrl = BZip2.Decompress(patch, (int)ctrlStart, (int)ctrlLength);
            byte[] diff = BZip2.Decompress(patch, (int)diffStart, (int)diffLength);
            byte[] extra = BZip2.Decompress(patch, (int)extraStart, (int)(patchEnd - extraStart));

            byte[] result = new byte[newSize];
            long oldPos = 0, newPos = 0;
            int ci = 0;
            long di = 0, ei = 0;
            while (newPos < newSize)
            {
                if (ci + 24 > ctrl.Length) throw new OtaException("Corrupt bsdiff control data");
                long x = OffTin(ctrl, ci), y = OffTin(ctrl, ci + 8), z = OffTin(ctrl, ci + 16);
                ci += 24;
                if (x < 0 || y < 0 || newPos + x > newSize || di + x > diff.Length) throw new OtaException("Corrupt bsdiff patch");
                for (long i = 0; i < x; i++)
                {
                    long o = oldPos + i;
                    byte value = diff[di + i];
                    if (o >= 0 && o < oldLength) value = (byte)(value + old[oldOffset + o]);
                    result[newPos + i] = value;
                }
                di += x;
                newPos += x;
                oldPos += x;
                if (newPos + y > newSize || ei + y > extra.Length) throw new OtaException("Corrupt bsdiff patch");
                Buffer.BlockCopy(extra, (int)ei, result, (int)newPos, (int)y);
                ei += y;
                newPos += y;
                oldPos += z;
            }
            return result;
        }
    }

    // IMGDIFF2 patches (Android applypatch): normal, deflate and raw chunks.
    internal static class ImgPatch
    {
        public static byte[] Apply(byte[] source, byte[] patch, long patchOffset, long patchLength)
        {
            long end = patchOffset + patchLength;
            if (Encoding.ASCII.GetString(patch, (int)patchOffset, 8) != "IMGDIFF2") throw new OtaException("Not an IMGDIFF2 patch");
            int chunks = BitConverter.ToInt32(patch, (int)patchOffset + 8);
            long pos = patchOffset + 12;
            MemoryStream output = new MemoryStream();
            for (int c = 0; c < chunks; c++)
            {
                int type = BitConverter.ToInt32(patch, (int)pos);
                pos += 4;
                if (type == 0) // CHUNK_NORMAL
                {
                    long srcStart = BitConverter.ToInt64(patch, (int)pos);
                    long srcLength = BitConverter.ToInt64(patch, (int)pos + 8);
                    long chunkPatch = BitConverter.ToInt64(patch, (int)pos + 16);
                    pos += 24;
                    CheckSource(source, srcStart, srcLength);
                    byte[] data = BsPatch.Apply(source, srcStart, srcLength, patch, patchOffset + chunkPatch, end);
                    output.Write(data, 0, data.Length);
                }
                else if (type == 2) // CHUNK_DEFLATE
                {
                    long srcStart = BitConverter.ToInt64(patch, (int)pos);
                    long srcLength = BitConverter.ToInt64(patch, (int)pos + 8);
                    long chunkPatch = BitConverter.ToInt64(patch, (int)pos + 16);
                    long srcExpanded = BitConverter.ToInt64(patch, (int)pos + 24);
                    long targetExpanded = BitConverter.ToInt64(patch, (int)pos + 32);
                    int level = BitConverter.ToInt32(patch, (int)pos + 40);
                    int method = BitConverter.ToInt32(patch, (int)pos + 44);
                    int windowBits = BitConverter.ToInt32(patch, (int)pos + 48);
                    int memLevel = BitConverter.ToInt32(patch, (int)pos + 52);
                    int strategy = BitConverter.ToInt32(patch, (int)pos + 56);
                    pos += 60;
                    CheckSource(source, srcStart, srcLength);
                    byte[] expanded = Zlib.InflateRaw(source, (int)srcStart, (int)srcLength, srcExpanded);
                    byte[] target = BsPatch.Apply(expanded, 0, expanded.LongLength, patch, patchOffset + chunkPatch, end);
                    if (target.LongLength != targetExpanded) throw new OtaException("imgdiff: wrong expanded target size");
                    byte[] compressed = Zlib.Deflate(target, level, method, windowBits, memLevel, strategy);
                    output.Write(compressed, 0, compressed.Length);
                }
                else if (type == 3) // CHUNK_RAW
                {
                    int length = BitConverter.ToInt32(patch, (int)pos);
                    pos += 4;
                    if (pos + length > end) throw new OtaException("imgdiff: raw chunk beyond patch");
                    output.Write(patch, (int)pos, length);
                    pos += length;
                }
                else
                {
                    throw new OtaException("imgdiff: unsupported chunk type " + type);
                }
            }
            return output.ToArray();
        }

        private static void CheckSource(byte[] source, long start, long length)
        {
            if (start < 0 || length < 0 || start + length > source.LongLength) throw new OtaException("imgdiff: source chunk out of range");
        }
    }

    public static class Ota
    {
        private static ZipArchiveEntry Entry(ZipArchive zip, string name)
        {
            ZipArchiveEntry entry = zip.GetEntry(name);
            if (entry == null) throw new OtaException("Missing in OTA package: " + name);
            return entry;
        }

        private static byte[] ReadEntry(ZipArchive zip, string name)
        {
            ZipArchiveEntry entry = Entry(zip, name);
            byte[] data = new byte[entry.Length];
            using (Stream stream = entry.Open()) RangeSet.ReadFully(stream, data, 0, data.Length);
            return data;
        }

        private static string[] Lines(byte[] data)
        {
            return Encoding.ASCII.GetString(data).Replace("\r", "").Split('\n');
        }

        private static Dictionary<string, long> PartitionSizes(ZipArchive zip)
        {
            Dictionary<string, long> sizes = new Dictionary<string, long>();
            foreach (string line in Lines(ReadEntry(zip, "dynamic_partitions_op_list")))
            {
                string[] f = line.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (f.Length == 3 && f[0] == "resize") sizes[f[1]] = long.Parse(f[2]);
            }
            return sizes;
        }

        // Full block OTA (V29): system/vendor/product from .new.dat.br, plus
        // the firmware images stored as plain files.
        public static void ExtractFull(string package, string outDir)
        {
            Directory.CreateDirectory(outDir);
            using (ZipArchive zip = ZipFile.OpenRead(package))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    if (!entry.FullName.EndsWith(".img")) continue;
                    string target = Path.Combine(outDir, Path.GetFileName(entry.FullName));
                    using (Stream input = entry.Open())
                    using (FileStream output = File.Create(target)) input.CopyTo(output);
                    Log.Write("  " + Path.GetFileName(entry.FullName));
                }
                foreach (KeyValuePair<string, long> partition in PartitionSizes(zip))
                {
                    Log.Write("  " + partition.Key + ".img (" + partition.Value / (1024 * 1024) + " MB)");
                    string[] lines = Lines(ReadEntry(zip, partition.Key + ".transfer.list"));
                    if (lines[0] != "4") throw new OtaException("Unsupported transfer list version");
                    string target = Path.Combine(outDir, partition.Key + ".img");
                    using (FileStream image = new FileStream(target, FileMode.Create, FileAccess.ReadWrite))
                    using (Stream compressed = Entry(zip, partition.Key + ".new.dat.br").Open())
                    using (Org.Brotli.Dec.BrotliInputStream data = new Org.Brotli.Dec.BrotliInputStream(compressed))
                    {
                        image.SetLength(partition.Value);
                        byte[] buffer = new byte[1 << 20];
                        for (int i = 4; i < lines.Length; i++)
                        {
                            string[] f = lines[i].Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                            if (f.Length == 0) continue;
                            if (f[0] == "erase" || f[0] == "zero") continue; // new file is already zero
                            if (f[0] != "new") throw new OtaException("Not a full OTA: " + f[0]);
                            RangeSet ranges = new RangeSet(f[1]);
                            for (int r = 0; r < ranges.Pairs.Length; r += 2)
                            {
                                if (ranges.Pairs[r + 1] * 4096 > partition.Value) throw new OtaException("Range outside image");
                                image.Seek(ranges.Pairs[r] * 4096, SeekOrigin.Begin);
                                long remaining = (ranges.Pairs[r + 1] - ranges.Pairs[r]) * 4096;
                                while (remaining > 0)
                                {
                                    int n = (int)Math.Min(remaining, buffer.Length);
                                    RangeSet.ReadFully(data, buffer, 0, n);
                                    image.Write(buffer, 0, n);
                                    remaining -= n;
                                }
                            }
                        }
                        if (data.Read(buffer, 0, 1) > 0) throw new OtaException("Unused new data");
                    }
                }
            }
        }

        // Incremental block OTA (V30) applied to the V29 images, like the
        // recovery's block_image_update() and patch_partition().
        public static void ApplyIncremental(string package, string sourceDir, string outDir)
        {
            Directory.CreateDirectory(outDir);
            using (ZipArchive zip = ZipFile.OpenRead(package))
            {
                string script = Encoding.ASCII.GetString(ReadEntry(zip, "META-INF/com/google/android/updater-script"));
                Dictionary<string, long> sizes = PartitionSizes(zip);
                foreach (string partition in new string[] { "system", "vendor", "product" })
                {
                    string source = Path.Combine(sourceDir, partition + ".img");
                    string target = Path.Combine(outDir, partition + ".img");
                    Match check = Regex.Match(script, "range_sha1\\(map_partition\\(\"" + partition +
                        "\"\\), \"([0-9,]+)\"\\) == \"([0-9a-f]{40})\"");
                    if (!check.Success) throw new OtaException("Missing source check for " + partition);
                    File.Copy(source, target, true);
                    using (FileStream image = new FileStream(target, FileMode.Open, FileAccess.ReadWrite))
                    {
                        byte[] blocks = new RangeSet(check.Groups[1].Value).Read(image);
                        if (Hex.Sha1(blocks, 0, blocks.Length) != check.Groups[2].Value)
                            throw new OtaException("V29 " + partition + " is not the expected source");
                        long size;
                        if (sizes.TryGetValue(partition, out size) && size > image.Length) image.SetLength(size);
                        Log.Write("  " + partition + ".img");
                        UpdateBlocks(zip, partition, image);
                    }
                }

                string normalized = Regex.Replace(script, "concat\\(((?:\\s*\"[^\"]*\"\\s*,?)+)\\)", delegate (Match m)
                {
                    StringBuilder sb = new StringBuilder("\"");
                    foreach (Match part in Regex.Matches(m.Groups[1].Value, "\"([^\"]*)\"")) sb.Append(part.Groups[1].Value);
                    return sb.Append('"').ToString();
                });
                // patch_partition(TARGET, SOURCE, patch)
                Regex patchCall = new Regex("patch_partition\\(\"EMMC:[^\":]+/([^/\":]+):(\\d+):([0-9a-f]{40})\",\\s*" +
                    "\"EMMC:[^\":]+/[^/\":]+:(\\d+):([0-9a-f]{40})\",\\s*package_extract_file\\(\"([^\"]+)\"\\)\\)");
                HashSet<string> done = new HashSet<string>();
                foreach (Match m in patchCall.Matches(normalized))
                {
                    string partition = m.Groups[1].Value;
                    if (partition.EndsWith("bak") || done.Contains(partition)) continue;
                    long newSize = long.Parse(m.Groups[2].Value), oldSize = long.Parse(m.Groups[4].Value);
                    string newSha = m.Groups[3].Value, oldSha = m.Groups[5].Value;
                    byte[] old = File.ReadAllBytes(Path.Combine(sourceDir, partition + ".img"));
                    if (old.LongLength != oldSize || Hex.Sha1(old, 0, old.Length) != oldSha)
                        throw new OtaException("V29 " + partition + " is not the expected source");
                    byte[] patch = ReadEntry(zip, m.Groups[6].Value);
                    byte[] result = ImgPatch.Apply(old, patch, 0, patch.LongLength);
                    if (result.LongLength != newSize || Hex.Sha1(result, 0, result.Length) != newSha)
                        throw new OtaException("Patched " + partition + " does not match the OTA");
                    File.WriteAllBytes(Path.Combine(outDir, partition + ".img"), result);
                    Log.Write("  " + partition + ".img");
                    done.Add(partition);
                }
                foreach (string required in new string[] { "boot", "dtbo", "modem", "vbmeta", "vbmeta_system" })
                    if (!done.Contains(required)) throw new OtaException("OTA did not patch " + required);
                File.Copy(Path.Combine(sourceDir, "adspso.img"), Path.Combine(outDir, "adspso.img"), true);
                Log.Write("  adspso.img (unchanged from V29)");
            }
        }

        private static void UpdateBlocks(ZipArchive zip, string partition, FileStream image)
        {
            string[] lines = Lines(ReadEntry(zip, partition + ".transfer.list"));
            if (lines[0] != "4") throw new OtaException("Unsupported transfer list version");
            byte[] patchData = ReadEntry(zip, partition + ".patch.dat");
            Dictionary<string, byte[]> stash = new Dictionary<string, byte[]>();
            using (Stream newData = Entry(zip, partition + ".new.dat").Open())
            {
                for (int i = 4; i < lines.Length; i++)
                {
                    string[] f = lines[i].Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (f.Length == 0) continue;
                    switch (f[0])
                    {
                        case "stash":
                        {
                            byte[] data = new RangeSet(f[2]).Read(image);
                            if (Hex.Sha1(data, 0, data.Length) != f[1]) throw new OtaException("Stash hash mismatch");
                            stash[f[1]] = data;
                            break;
                        }
                        case "free":
                            stash.Remove(f[1]);
                            break;
                        case "erase":
                            break;
                        case "zero":
                        {
                            RangeSet ranges = new RangeSet(f[1]);
                            ranges.Write(image, new byte[ranges.Blocks * 4096]);
                            break;
                        }
                        case "new":
                        {
                            RangeSet ranges = new RangeSet(f[1]);
                            byte[] data = new byte[ranges.Blocks * 4096];
                            RangeSet.ReadFully(newData, data, 0, data.Length);
                            ranges.Write(image, data);
                            break;
                        }
                        case "move":
                        {
                            RangeSet target = new RangeSet(f[2]);
                            byte[] data = LoadSource(image, stash, f, 3);
                            if (Hex.Sha1(data, 0, data.Length) != f[1]) throw new OtaException("move: source hash mismatch");
                            target.Write(image, data);
                            break;
                        }
                        case "bsdiff":
                        case "imgdiff":
                        {
                            long offset = long.Parse(f[1]), length = long.Parse(f[2]);
                            string srcHash = f[3], tgtHash = f[4];
                            RangeSet target = new RangeSet(f[5]);
                            byte[] data = LoadSource(image, stash, f, 6);
                            if (Hex.Sha1(data, 0, data.Length) != srcHash) throw new OtaException(f[0] + ": source hash mismatch");
                            byte[] result = f[0] == "bsdiff"
                                ? BsPatch.Apply(data, 0, data.LongLength, patchData, offset, offset + length)
                                : ImgPatch.Apply(data, patchData, offset, length);
                            if (result.LongLength != target.Blocks * 4096) throw new OtaException(f[0] + ": wrong output size");
                            if (Hex.Sha1(result, 0, result.Length) != tgtHash) throw new OtaException(f[0] + ": target hash mismatch");
                            target.Write(image, result);
                            break;
                        }
                        default:
                            throw new OtaException("Unknown transfer command: " + f[0]);
                    }
                }
                if (newData.ReadByte() >= 0) throw new OtaException("Unused new data");
            }
        }

        // "<blocks> <src ranges> [<buffer map> <stash id>:<ranges> ...]" or
        // "<blocks> - <stash id>:<ranges> ..."
        private static byte[] LoadSource(FileStream image, Dictionary<string, byte[]> stash, string[] f, int i)
        {
            long blocks = long.Parse(f[i]);
            byte[] buffer = new byte[blocks * 4096];
            int next = i + 2;
            if (f[i + 1] != "-")
            {
                byte[] source = new RangeSet(f[i + 1]).Read(image);
                if (next < f.Length)
                {
                    new RangeSet(f[next]).Scatter(source, buffer);
                    next++;
                }
                else
                {
                    if (source.Length != buffer.Length) throw new OtaException("Source size mismatch");
                    buffer = source;
                }
            }
            for (; next < f.Length; next++)
            {
                int colon = f[next].IndexOf(':');
                byte[] stashed;
                if (colon < 0 || !stash.TryGetValue(f[next].Substring(0, colon), out stashed))
                    throw new OtaException("Missing stash " + f[next]);
                new RangeSet(f[next].Substring(colon + 1)).Scatter(stashed, buffer);
            }
            return buffer;
        }

        public static string Sha256(string path)
        {
            return Hex.FileSha256(path);
        }
    }
}
