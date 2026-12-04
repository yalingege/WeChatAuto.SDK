using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace WeChatAuto.DataBase_SDK.Core
{
    /// <summary>
    /// 微信 extra_buffer 里用到的最小 protobuf 读取器。
    /// 只解析 varint / length-delimited / 64-bit / 32-bit 四种 wire type，遇到未知字段直接跳过。
    /// </summary>
    internal readonly struct WeChatProtoField
    {
        public WeChatProtoField(int number, int wireType, ulong varint, byte[] bytes)
        {
            Number = number;
            WireType = wireType;
            Varint = varint;
            Bytes = bytes;
        }

        public int Number { get; }
        public int WireType { get; }
        public ulong Varint { get; }
        public byte[] Bytes { get; }

        public string Utf8 => Bytes == null
            ? string.Empty
            : Encoding.UTF8.GetString(Bytes).Replace("\0", string.Empty);
    }

    internal static class WeChatProtoBuf
    {
        public static List<WeChatProtoField> Parse(byte[] buffer)
        {
            var result = new List<WeChatProtoField>();
            if (buffer == null || buffer.Length == 0)
                return result;

            int pos = 0;
            try
            {
                while (pos < buffer.Length)
                {
                    ulong tag = ReadVarint(buffer, ref pos);
                    int number = (int)(tag >> 3);
                    int wire = (int)(tag & 7);
                    if (number <= 0)
                        break;

                    ulong varint = 0;
                    byte[] bytes = Array.Empty<byte>();
                    switch (wire)
                    {
                        case 0:
                            varint = ReadVarint(buffer, ref pos);
                            break;
                        case 1:
                            if (pos + 8 > buffer.Length) return result;
                            bytes = new byte[8];
                            Buffer.BlockCopy(buffer, pos, bytes, 0, 8);
                            pos += 8;
                            break;
                        case 2:
                            int len = (int)ReadVarint(buffer, ref pos);
                            if (len < 0 || pos + len > buffer.Length) return result;
                            bytes = new byte[len];
                            Buffer.BlockCopy(buffer, pos, bytes, 0, len);
                            pos += len;
                            break;
                        case 5:
                            if (pos + 4 > buffer.Length) return result;
                            bytes = new byte[4];
                            Buffer.BlockCopy(buffer, pos, bytes, 0, 4);
                            pos += 4;
                            break;
                        default:
                            return result;
                    }

                    result.Add(new WeChatProtoField(number, wire, varint, bytes));
                }
            }
            catch (EndOfStreamException)
            {
                // 尾部截断时保留已经解析出来的字段，避免整条记录丢弃。
            }
            return result;
        }

        public static ulong GetVarint(List<WeChatProtoField> fields, int number, ulong defaultValue = 0)
        {
            foreach (var f in fields)
                if (f.Number == number && f.WireType == 0)
                    return f.Varint;
            return defaultValue;
        }

        public static string GetUtf8(List<WeChatProtoField> fields, int number)
        {
            foreach (var f in fields)
                if (f.Number == number && f.WireType == 2)
                    return f.Utf8;
            return string.Empty;
        }

        /// <summary>
        /// 读取 repeated varint：兼容 packed（field 30 常见）与 unpacked 两种编码。
        /// </summary>
        public static List<long> GetVarints(List<WeChatProtoField> fields, int number)
        {
            var result = new List<long>();
            foreach (var f in fields)
            {
                if (f.Number != number)
                    continue;
                if (f.WireType == 0)
                {
                    result.Add((long)f.Varint);
                }
                else if (f.WireType == 2 && f.Bytes != null)
                {
                    int pos = 0;
                    while (pos < f.Bytes.Length)
                        result.Add((long)ReadVarint(f.Bytes, ref pos));
                }
            }
            return result;
        }

        public static List<List<WeChatProtoField>> GetMessages(List<WeChatProtoField> fields, int number)
        {
            var result = new List<List<WeChatProtoField>>();
            foreach (var f in fields)
                if (f.Number == number && f.WireType == 2 && f.Bytes != null)
                    result.Add(Parse(f.Bytes));
            return result;
        }

        private static ulong ReadVarint(byte[] buffer, ref int pos)
        {
            ulong value = 0;
            int shift = 0;
            while (pos < buffer.Length && shift < 64)
            {
                byte b = buffer[pos++];
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                    return value;
                shift += 7;
            }
            throw new EndOfStreamException();
        }
    }
}
