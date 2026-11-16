// EapSession.Tlv.cs - FAST / TEAP / TTLS / PEAP 共通の TLV・AVP・内部 MS-CHAPv2 ヘルパー

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace RadiusTest
{
    public static class FastTlvType
    {
        public const ushort VendorIdentityType = 2;
        public const ushort Result = 3;
        public const ushort EapPayload = 9;
        public const ushort IntermediateResult = 10;
        public const ushort CryptoBinding = 12;
        public const ushort BasicPasswordAuthReq = 13;
        public const ushort BasicPasswordAuthResp = 14;
        public const ushort IdentityType = 17;
    }

    public static class TlvResult
    {
        public const ushort Success = 1;
    }

    public partial class EapSession
    {
        // --------------------------------------------------------------
        // 内部 EAP-MSCHAPv2 共通ヘルパー (PEAP / EAP-FAST / EAP-TEAP)
        // --------------------------------------------------------------
        private byte[] BuildInnerMsChapv2Response(byte mschapId, byte[] authChallenge, out string expectedAuthResp, bool includeTypePrefix)
        {
            byte[] peerChallenge = new byte[16];
            RandomNumberGenerator.Fill(peerChallenge);

            byte[] ntResponse = Crypto.GenerateMsChap2Response(_o.User!, _o.Pass!, authChallenge, peerChallenge);
            expectedAuthResp = Crypto.GenerateAuthenticatorResponse(_o.Pass ?? "", ntResponse, peerChallenge, authChallenge, _o.User ?? "");

            byte[] userBytes = Encoding.UTF8.GetBytes(_o.User!);
            int msPayloadLen = 5 + 49 + userBytes.Length;
            int prefix = includeTypePrefix ? 1 : 0;

            byte[] respData = new byte[prefix + msPayloadLen];
            if (includeTypePrefix) respData[0] = EapType.MsChapV2; // Type: EAP-MSCHAPv2 (PEAPv0 用)
            respData[prefix + 0] = 2; // OpCode: Response
            respData[prefix + 1] = mschapId;
            respData[prefix + 2] = (byte)(msPayloadLen >> 8);
            respData[prefix + 3] = (byte)msPayloadLen;
            respData[prefix + 4] = 49; // Value-Size
            Buffer.BlockCopy(peerChallenge, 0, respData, prefix + 5, 16);
            // respData[prefix + 21..28] は予約 0
            Buffer.BlockCopy(ntResponse, 0, respData, prefix + 29, 24);
            respData[prefix + 53] = 0; // Flags
            Buffer.BlockCopy(userBytes, 0, respData, prefix + 54, userBytes.Length);
            return respData;
        }

        private static bool VerifyInnerMsChapv2Success(string phaseTag, string succStr, string? expectedAuthResp, out string? failureReason)
        {
            string safeSuccStr = Printer.SanitizeControlChars(succStr);
            if (!Crypto.VerifyMsChap2SuccessString(succStr, expectedAuthResp))
            {
                Progress.Log(phaseTag, PState.Fail, $"サーバー相互認証の検証に失敗しました (偽サーバーの可能性): AuthenticatorResponse 不一致 (受信=\"{safeSuccStr}\", 期待=\"S={expectedAuthResp}\")");
                failureReason = "MS-CHAPv2 mutual authentication failed";
                return false;
            }

            Progress.Log(phaseTag, PState.Ok, $"内部 MS-CHAPv2 サーバー認証成功 (相互認証一致: \"{safeSuccStr}\")");
            failureReason = null;
            return true;
        }
        // --------------------------------------------------------------
        // EAP-FAST / EAP-TEAP / EAP-TTLS 共通の TLV・AVP ヘルパー
        // --------------------------------------------------------------
        public class FastTlvItem
        {
            public ushort Type;
            public byte[] Value = Array.Empty<byte>();
        }

        private static List<FastTlvItem> ParseFastTlvs(byte[]? chunk)
        {
            var list = new List<FastTlvItem>();
            if (chunk == null) return list;
            int offset = 0;
            while (offset + 4 <= chunk.Length)
            {
                ushort typeField = BinaryPrimitives.ReadUInt16BigEndian(chunk.AsSpan(offset, 2));
                ushort tlvType = (ushort)(typeField & 0x3FFF);
                ushort len = BinaryPrimitives.ReadUInt16BigEndian(chunk.AsSpan(offset + 2, 2));
                offset += 4;
                if (len > chunk.Length - offset)
                {
                    // TLV 長フィールドがバッファ残量を超過している不正データは安全に処理を終了
                    break;
                }
                byte[] val = new byte[len];
                Buffer.BlockCopy(chunk, offset, val, 0, len);
                offset += len;
                list.Add(new FastTlvItem { Type = tlvType, Value = val });
            }
            return list;
        }

        /// <summary>
        /// EAP-FAST / EAP-TEAP 共通の EAP-Payload TLV (Type 9) を処理します。
        /// </summary>
        private bool ProcessInnerEapPayloadTlv(
            string phaseTag,
            byte[] tlvValue,
            Stream respStream,
            Action<Stream>? beforeIdentityWrite,
            ref bool phase2Completed,
            ref bool innerSuccess,
            ref string? expectedAuthResp,
            ref string? failureReason)
        {
            var inEap = EapPacket.Parse(tlvValue, 0, tlvValue.Length);
            if (inEap == null) return false;

            if (inEap.Code == EapCode.Request)
            {
                Progress.Log(phaseTag, PState.Ok, $"内部 EAP-Request 受信 id={inEap.Identifier} タイプ={EapPacket.TypeName(inEap.Type)}");

                if (inEap.Type == EapType.Identity)
                {
                    Progress.Log(phaseTag, PState.Ok, $"内部 EAP-Response/Identity を送信: ユーザー=\"{_o.User}\"");
                    var innerIdResp = new EapPacket
                    {
                        Code = EapCode.Response,
                        Identifier = inEap.Identifier,
                        Type = EapType.Identity,
                        Data = Encoding.UTF8.GetBytes(_o.User!)
                    };
                    beforeIdentityWrite?.Invoke(respStream);
                    WriteFastTlv(respStream, FastTlvType.EapPayload, innerIdResp.Encode(), mandatory: true);
                    return true;
                }
                if (inEap.Type == EapType.Gtc)
                {
                    string prompt = Printer.SanitizeControlChars(Encoding.UTF8.GetString(inEap.Data));
                    Progress.Log(phaseTag, PState.Ok, $"内部 EAP-GTC チャレンジ: \"{prompt}\"");
                    Progress.Log(phaseTag, PState.Ok, "内部 EAP-GTC レスポンスを送信");
                    var gtcResp = new EapPacket
                    {
                        Code = EapCode.Response,
                        Identifier = inEap.Identifier,
                        Type = EapType.Gtc,
                        Data = Encoding.UTF8.GetBytes(_o.Pass ?? "")
                    };
                    WriteFastTlv(respStream, FastTlvType.EapPayload, gtcResp.Encode(), mandatory: true);
                    phase2Completed = true;
                    return true;
                }
                if (inEap.Type == EapType.MsChapV2 && inEap.Data.Length >= 2)
                {
                    byte opCode = inEap.Data[0];
                    byte mschapId = inEap.Data[1];
                    if (opCode == 1) // チャレンジ
                    {
                        if (inEap.Data.Length < 21) return false;
                        byte[] authChallenge = new byte[16];
                        Buffer.BlockCopy(inEap.Data, 5, authChallenge, 0, 16);

                        byte[] respData = BuildInnerMsChapv2Response(mschapId, authChallenge, out expectedAuthResp, includeTypePrefix: false);

                        Progress.Log(phaseTag, PState.Ok, "内部 EAP-MSCHAPv2 レスポンスを送信");
                        var msResp = new EapPacket
                        {
                            Code = EapCode.Response,
                            Identifier = inEap.Identifier,
                            Type = EapType.MsChapV2,
                            Data = respData
                        };
                        WriteFastTlv(respStream, FastTlvType.EapPayload, msResp.Encode(), mandatory: true);
                        return true;
                    }
                    if (opCode == 3) // サーバー認証成功
                    {
                        string succStr = inEap.Data.Length > 4 ? Encoding.ASCII.GetString(inEap.Data, 4, inEap.Data.Length - 4) : "";
                        if (!VerifyInnerMsChapv2Success(phaseTag, succStr, expectedAuthResp, out failureReason))
                        {
                            return false;
                        }
                        phase2Completed = true;

                        byte[] ackData = new byte[4] { 3, mschapId, 0, 4 };
                        var msAck = new EapPacket
                        {
                            Code = EapCode.Response,
                            Identifier = inEap.Identifier,
                            Type = EapType.MsChapV2,
                            Data = ackData
                        };
                        WriteFastTlv(respStream, FastTlvType.EapPayload, msAck.Encode(), mandatory: true);
                        return true;
                    }
                }
            }
            else if (inEap.Code == EapCode.Success)
            {
                Progress.Log(phaseTag, PState.Ok, $"内部 EAP-Success 受信 id={inEap.Identifier}");
                if (!phase2Completed)
                {
                    failureReason = "Premature EAP-Success without Phase 2 authentication";
                    return false;
                }
                innerSuccess = true;
            }
            else if (inEap.Code == EapCode.Failure)
            {
                Progress.Log(phaseTag, PState.Fail, $"内部 EAP-Failure 受信 id={inEap.Identifier}");
                failureReason = "内部 EAP-Failure を受信しました。";
            }

            return false;
        }

        /// <summary>
        /// EAP-FAST / EAP-TEAP 共通の Intermediate-Result TLV (Type 10) を処理します。
        /// </summary>
        private static bool ProcessIntermediateResultTlv(string phaseTag, byte[] tlvValue, Stream respStream, ref string? failureReason)
        {
            if (tlvValue.Length < 2) return false;
            ushort res = BinaryPrimitives.ReadUInt16BigEndian(tlvValue);
            if (res == TlvResult.Success)
            {
                Progress.Log(phaseTag, PState.Ok, "中間結果 (Intermediate-Result) TLV: 成功");
                WriteFastTlv(respStream, FastTlvType.IntermediateResult, new byte[] { 0x00, 0x01 }, mandatory: true);
                return true;
            }

            Progress.Log(phaseTag, PState.Fail, $"中間結果 (Intermediate-Result) TLV: 失敗 ({res})");
            failureReason = $"Intermediate-Result failure {res}";
            return false;
        }

        /// <summary>
        /// EAP-FAST / EAP-TEAP 共通の Result TLV (Type 3) を処理します。
        /// </summary>
        private static bool ProcessResultTlv(string phaseTag, byte[] tlvValue, Stream respStream, bool phase2Completed, ref bool innerSuccess, ref string? failureReason)
        {
            if (tlvValue.Length < 2) return false;
            ushort res = BinaryPrimitives.ReadUInt16BigEndian(tlvValue);
            if (res == TlvResult.Success)
            {
                if (!phase2Completed)
                {
                    Progress.Log(phaseTag, PState.Fail, "脆弱性検知 (CVE-2023-52160 類似): Phase 2 認証が完了する前に Result TLV (Success) を受信しました。");
                    failureReason = "Premature Result TLV without Phase 2 authentication";
                    return false;
                }
                Progress.Log(phaseTag, PState.Ok, "最終結果 (Result) TLV: 成功");
                innerSuccess = true;
                WriteFastTlv(respStream, FastTlvType.Result, new byte[] { 0x00, 0x01 }, mandatory: true);
                return true;
            }

            Progress.Log(phaseTag, PState.Fail, $"最終結果 (Result) TLV: 失敗 ({res})");
            failureReason = $"Result TLV failure {res}";
            return false;
        }

        private static void WriteFastTlv(Stream s, ushort type, byte[]? val, bool mandatory = true)
        {
            ArgumentNullException.ThrowIfNull(s);
            val ??= Array.Empty<byte>();
            if (val.Length > 65535)
                throw new InvalidOperationException($"TLV 値サイズ ({val.Length} バイト) が 16bit 上限を超えています。");

            ushort typeField = (ushort)(type | (mandatory ? 0x8000 : 0x0000));
            Span<byte> hdr = stackalloc byte[4];
            BinaryPrimitives.WriteUInt16BigEndian(hdr[..2], typeField);
            BinaryPrimitives.WriteUInt16BigEndian(hdr[2..4], (ushort)val.Length);
            s.Write(hdr);
            s.Write(val, 0, val.Length);
        }

        private static byte[] CreateAvp(uint code, byte[] data, bool mandatory = true)
        {
            int avpLen = 8 + data.Length;
            int pad = (4 - (avpLen % 4)) % 4;
            byte[] b = new byte[avpLen + pad];
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(0, 4), code);
            b[4] = mandatory ? (byte)0x40 : (byte)0x00;
            b[5] = (byte)(avpLen >> 16);
            b[6] = (byte)(avpLen >> 8);
            b[7] = (byte)avpLen;
            Buffer.BlockCopy(data, 0, b, 8, data.Length);
            return b;
        }

        private static byte[] CreateVendorAvp(uint vendorId, uint code, byte[] data, bool mandatory = false)
        {
            int avpLen = 12 + data.Length;
            int pad = (4 - (avpLen % 4)) % 4;
            byte[] b = new byte[avpLen + pad];
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(0, 4), code);
            b[4] = (byte)(0x80 | (mandatory ? 0x40 : 0x00)); // V-bit = 1 (Vendor-Specific)
            b[5] = (byte)(avpLen >> 16);
            b[6] = (byte)(avpLen >> 8);
            b[7] = (byte)avpLen;
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8, 4), vendorId);
            Buffer.BlockCopy(data, 0, b, 12, data.Length);
            return b;
        }
    }
}
