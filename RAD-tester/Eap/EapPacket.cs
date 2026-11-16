// EapPacket.cs - EAP パケット構造体 (RFC 3748)

using System;

namespace RadiusTest
{
    public static class EapCode
    {
        public const byte Request = 1;
        public const byte Response = 2;
        public const byte Success = 3;
        public const byte Failure = 4;
    }

    public static class EapType
    {
        public const byte Identity = 1;
        public const byte Notification = 2;
        public const byte Nak = 3;
        public const byte Md5Challenge = 4;
        public const byte Gtc = 6;
        public const byte Tls = 13;
        public const byte Ttls = 21;
        public const byte Peap = 25;
        public const byte MsChapV2 = 26;
        public const byte Tlv = 33;
        public const byte Fast = 43;
        public const byte Teap = 55;
    }

    public static class EapTlsFlags
    {
        public const byte LengthIncluded = 0x80;
        public const byte MoreFragments = 0x40;
        public const byte Start = 0x20;
        public const byte Version1 = 0x01;
        public const byte Version0 = 0x00;
    }

    // ------------------------------------------------------------------
    // EAP パケット構造体 (RFC 3748)
    // ------------------------------------------------------------------
    public class EapPacket
    {
        public byte Code;        // EapCode: 1=Request, 2=Response, 3=Success, 4=Failure
        public byte Identifier;
        public byte Type;        // EapType: 1=Identity, 6=GTC, 13=EAP-TLS, 21=EAP-TTLS, 25=PEAP, 26=MS-CHAPv2, 43=FAST, 55=TEAP
        public byte[] Data = Array.Empty<byte>();

        public static string CodeName(byte code) => code switch
        {
            EapCode.Request => "Request",
            EapCode.Response => "Response",
            EapCode.Success => "Success",
            EapCode.Failure => "Failure",
            _ => $"Code-{code}"
        };

        public static string TypeName(byte type) => type switch
        {
            EapType.Identity => "Identity",
            EapType.Notification => "Notification",
            EapType.Nak => "NAK",
            EapType.Md5Challenge => "MD5-Challenge",
            EapType.Gtc => "EAP-GTC",
            EapType.Tls => "EAP-TLS",
            EapType.Ttls => "EAP-TTLS",
            EapType.Peap => "PEAP",
            EapType.MsChapV2 => "EAP-MSCHAPv2",
            EapType.Fast => "EAP-FAST",
            EapType.Teap => "EAP-TEAP",
            _ => $"Type-{type}"
        };

        public byte[] Encode()
        {
            if (Code == EapCode.Success || Code == EapCode.Failure)
            {
                byte[] b = new byte[4];
                b[0] = Code;
                b[1] = Identifier;
                b[2] = 0;
                b[3] = 4;
                return b;
            }

            int len = 5 + (Data?.Length ?? 0);
            if (len > 65535)
                throw new InvalidOperationException($"EAP パケット長 ({len} バイト) がプロトコル上限 (65535 バイト) を超えています。");

            byte[] buf = new byte[len];
            buf[0] = Code;
            buf[1] = Identifier;
            buf[2] = (byte)(len >> 8);
            buf[3] = (byte)len;
            buf[4] = Type;
            if (Data != null && Data.Length > 0)
            {
                Buffer.BlockCopy(Data, 0, buf, 5, Data.Length);
            }
            return buf;
        }

        public static EapPacket? Parse(byte[]? buf, int offset, int length)
        {
            if (buf == null || offset < 0 || length < 4 || offset > buf.Length - length) return null;
            byte code = buf[offset];
            byte id = buf[offset + 1];
            int pktLen = (buf[offset + 2] << 8) | buf[offset + 3];
            int effectiveLen = Math.Min(pktLen, length);
            if (effectiveLen < 4) return null;

            var p = new EapPacket { Code = code, Identifier = id };
            if (code == EapCode.Request || code == EapCode.Response)
            {
                if (effectiveLen >= 5)
                {
                    p.Type = buf[offset + 4];
                    p.Data = new byte[effectiveLen - 5];
                    Buffer.BlockCopy(buf, offset + 5, p.Data, 0, p.Data.Length);
                }
            }
            return p;
        }
    }
}
