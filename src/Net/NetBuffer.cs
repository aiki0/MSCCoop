using System;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace MSCCoop.Net
{
    [StructLayout(LayoutKind.Explicit)]
    struct FloatBits
    {
        [FieldOffset(0)] public float F;
        [FieldOffset(0)] public uint U;
    }

    /// <summary>Little-endian growable binary writer. Reused to avoid GC churn.</summary>
    sealed class NetWriter
    {
        byte[] buf;
        int len;

        public NetWriter(int capacity = 1024) { buf = new byte[capacity]; }

        public byte[] Buffer { get { return buf; } }
        public int Length { get { return len; } }
        public void Reset() { len = 0; }

        void Ensure(int n)
        {
            if (len + n > buf.Length)
                Array.Resize(ref buf, Math.Max(buf.Length * 2, len + n));
        }

        public void U8(byte v) { Ensure(1); buf[len++] = v; }
        public void Bool(bool v) { U8(v ? (byte)1 : (byte)0); }
        public void U16(ushort v) { Ensure(2); buf[len++] = (byte)v; buf[len++] = (byte)(v >> 8); }

        public void U32(uint v)
        {
            Ensure(4);
            buf[len++] = (byte)v; buf[len++] = (byte)(v >> 8);
            buf[len++] = (byte)(v >> 16); buf[len++] = (byte)(v >> 24);
        }

        public void U64(ulong v) { U32((uint)v); U32((uint)(v >> 32)); }
        public void F32(float v) { var b = new FloatBits(); b.F = v; U32(b.U); }

        public void Str(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s ?? "");
            int n = Math.Min(b.Length, ushort.MaxValue);
            U16((ushort)n);
            Bytes(b, 0, n);
        }

        public void Bytes(byte[] src, int offset, int count)
        {
            Ensure(count);
            System.Buffer.BlockCopy(src, offset, buf, len, count);
            len += count;
        }

        public void Vec3(Vector3 v) { F32(v.x); F32(v.y); F32(v.z); }
        public void Quat(Quaternion q) { F32(q.x); F32(q.y); F32(q.z); F32(q.w); }
    }

    sealed class NetReader
    {
        readonly byte[] buf;
        int pos;
        readonly int end;

        public NetReader(byte[] data, int length) { buf = data; end = length; }
        public NetReader(byte[] data, int offset, int length) { buf = data; pos = offset; end = offset + length; }

        public int Remaining { get { return end - pos; } }

        void Need(int n)
        {
            if (pos + n > end) throw new IndexOutOfRangeException("NetReader overrun");
        }

        public byte U8() { Need(1); return buf[pos++]; }
        public bool Bool() { return U8() != 0; }
        public ushort U16() { Need(2); ushort v = (ushort)(buf[pos] | (buf[pos + 1] << 8)); pos += 2; return v; }

        public uint U32()
        {
            Need(4);
            uint v = (uint)(buf[pos] | (buf[pos + 1] << 8) | (buf[pos + 2] << 16) | (buf[pos + 3] << 24));
            pos += 4;
            return v;
        }

        public ulong U64() { ulong lo = U32(); ulong hi = U32(); return lo | (hi << 32); }
        public float F32() { var b = new FloatBits(); b.U = U32(); return b.F; }

        public string Str()
        {
            int n = U16();
            Need(n);
            string s = Encoding.UTF8.GetString(buf, pos, n);
            pos += n;
            return s;
        }

        public byte[] Bytes(int n)
        {
            Need(n);
            byte[] b = new byte[n];
            System.Buffer.BlockCopy(buf, pos, b, 0, n);
            pos += n;
            return b;
        }

        public Vector3 Vec3() { return new Vector3(F32(), F32(), F32()); }
        public Quaternion Quat() { return new Quaternion(F32(), F32(), F32(), F32()); }
    }
}
