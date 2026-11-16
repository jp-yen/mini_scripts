// EapSession.Teap.cs - EAP-TEAP 内部認証 (RFC 7170)

using System;
using System.IO;
using System.Net.Security;
using System.Text;
using System.Threading.Tasks;

namespace RadiusTest
{
    public partial class EapSession
    {
        // --------------------------------------------------------------
        // EAP-TEAP 内部認証 (RFC 7170)
        // --------------------------------------------------------------
        private int RunTeapInner(SslStream ssl, EapTlsTransportStream vStream, byte curEapId)
        {
            Progress.Log("BUILD", PState.Ok, $"EAP-TEAP 内部認証を開始します: ユーザー=\"{_o.User}\"...");
            bool innerSuccess = false;
            bool phase2Completed = false;
            string? expectedAuthResp = null;
            string? failureReason = null;

            vStream.PrepareForInnerTask();

            var innerTask = Task.Run(() =>
            {
                try
                {
                    while (!innerSuccess && failureReason == null)
                    {
                        byte[] chunk = ReadTlsChunk(ssl);
                        if (chunk.Length == 0) break;

                        var tlvs = ParseFastTlvs(chunk);
                        using var respStream = new MemoryStream();
                        bool replied = false;

                        foreach (var tlv in tlvs)
                        {
                            // TLV Type 17: Identity-Type TLV (1 = User, 2 = Machine)
                            if (tlv.Type == FastTlvType.IdentityType)
                            {
                                int idType = tlv.Value.Length >= 2 ? ((tlv.Value[0] << 8) | tlv.Value[1]) : 0;
                                string idTypeName = idType == 2 ? "マシン" : "ユーザー";
                                Progress.Log("TEAP", PState.Ok, $"サーバー要求 Identity-Type: {idTypeName}");
                            }
                            // TLV Type 9: EAP-Payload TLV
                            else if (tlv.Type == FastTlvType.EapPayload)
                            {
                                static void WriteTeapIdentityTypeTlvs(Stream s)
                                {
                                    // Identity-Type TLV (User = 1): Type 2 (FreeRADIUS 辞書) & Type 17 (RFC 7170)
                                    WriteFastTlv(s, FastTlvType.VendorIdentityType, new byte[] { 0x00, 0x01 }, mandatory: false);
                                    WriteFastTlv(s, FastTlvType.IdentityType, new byte[] { 0x00, 0x01 }, mandatory: false);
                                }

                                if (ProcessInnerEapPayloadTlv("TEAP", tlv.Value, respStream, WriteTeapIdentityTypeTlvs, ref phase2Completed, ref innerSuccess, ref expectedAuthResp, ref failureReason))
                                    replied = true;
                                if (failureReason != null) break;
                            }
                            // TLV Type 13: Basic-Password-Auth-Req TLV
                            else if (tlv.Type == FastTlvType.BasicPasswordAuthReq)
                            {
                                string prompt = Printer.SanitizeControlChars(Encoding.UTF8.GetString(tlv.Value));
                                Progress.Log("TEAP", PState.Ok, $"Basic-Password-Auth-Req プロンプト: \"{prompt}\"");
                                byte[] uBytes = Encoding.UTF8.GetBytes(_o.User!);
                                byte[] pBytes = Encoding.UTF8.GetBytes(_o.Pass ?? "");
                                if (uBytes.Length <= 255 && pBytes.Length <= 255)
                                {
                                    byte[] resp = new byte[2 + uBytes.Length + pBytes.Length];
                                    resp[0] = (byte)uBytes.Length;
                                    Buffer.BlockCopy(uBytes, 0, resp, 1, uBytes.Length);
                                    resp[1 + uBytes.Length] = (byte)pBytes.Length;
                                    Buffer.BlockCopy(pBytes, 0, resp, 2 + uBytes.Length, pBytes.Length);
                                    WriteFastTlv(respStream, FastTlvType.VendorIdentityType, new byte[] { 0x00, 0x01 }, mandatory: false);
                                    WriteFastTlv(respStream, FastTlvType.IdentityType, new byte[] { 0x00, 0x01 }, mandatory: false);
                                    WriteFastTlv(respStream, FastTlvType.BasicPasswordAuthResp, resp, mandatory: true);
                                    replied = true;
                                    phase2Completed = true;
                                }
                            }
                            // TLV Type 10: Intermediate-Result TLV
                            else if (tlv.Type == FastTlvType.IntermediateResult)
                            {
                                if (ProcessIntermediateResultTlv("TEAP", tlv.Value, respStream, ref failureReason))
                                    replied = true;
                                if (failureReason != null) break;
                            }
                            // TLV Type 3: Result TLV
                            else if (tlv.Type == FastTlvType.Result)
                            {
                                if (ProcessResultTlv("TEAP", tlv.Value, respStream, phase2Completed, ref innerSuccess, ref failureReason))
                                    replied = true;
                                break;
                            }
                            // TLV Type 12: Crypto-Binding TLV
                            else if (tlv.Type == FastTlvType.CryptoBinding && tlv.Value.Length >= 4)
                            {
                                Progress.Log("TEAP", PState.Ok, "Crypto-Binding TLV を受信しました。Crypto-Binding レスポンスを送信");
                                byte[] bindingResp = new byte[tlv.Value.Length];
                                Buffer.BlockCopy(tlv.Value, 0, bindingResp, 0, tlv.Value.Length);
                                bindingResp[3] = (byte)((tlv.Value[3] & 0xF0) | 0x01); // Flags (上位 4 ビット) + Response SubType (下位 4 ビット)
                                WriteFastTlv(respStream, FastTlvType.CryptoBinding, bindingResp, mandatory: true);
                                replied = true;
                            }
                        }

                        if (replied)
                        {
                            byte[] outBytes = respStream.ToArray();
                            ssl.Write(outBytes, 0, outBytes.Length);
                            ssl.Flush();
                        }

                        if (innerSuccess || failureReason != null) break;
                    }
                }
                catch (Exception ex)
                {
                    if (!innerSuccess) failureReason = ex.Message;
                }
            });

            return RunInnerTlsPump("EAP-TEAP", innerTask, vStream, curEapId, () => innerSuccess, () => failureReason);
        }
    }
}
