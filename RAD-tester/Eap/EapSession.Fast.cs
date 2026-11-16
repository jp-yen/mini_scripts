// EapSession.Fast.cs - EAP-FAST 内部認証 (RFC 4851)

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
        // EAP-FAST 内部認証 (RFC 4851)
        // --------------------------------------------------------------
        private int RunFastInner(SslStream ssl, EapTlsTransportStream vStream, byte curEapId)
        {
            Progress.Log("BUILD", PState.Ok, $"EAP-FAST 内部認証を開始します: ユーザー=\"{_o.User}\"...");

            bool innerSuccess = false;
            bool phase2Completed = false;
            string? expectedAuthResp = null;
            string? failureReason = null;

            vStream.PrepareForInnerTask();

            var innerTask = Task.Run(() =>
            {
                try
                {
                    while (true)
                    {
                        byte[] chunk = ReadTlsChunk(ssl);
                        if (chunk.Length == 0) break;

                        var tlvs = ParseFastTlvs(chunk);
                        bool replied = false;

                        using var respStream = new MemoryStream();

                        foreach (var tlv in tlvs)
                        {
                            // TLV Type 9: EAP-Payload TLV (RFC 3748 EAP パケットを内包)
                            if (tlv.Type == FastTlvType.EapPayload)
                            {
                                if (ProcessInnerEapPayloadTlv("FAST", tlv.Value, respStream, null, ref phase2Completed, ref innerSuccess, ref expectedAuthResp, ref failureReason))
                                    replied = true;
                                if (failureReason != null) break;
                            }
                            // TLV Type 10: Intermediate-Result TLV
                            else if (tlv.Type == FastTlvType.IntermediateResult)
                            {
                                if (ProcessIntermediateResultTlv("FAST", tlv.Value, respStream, ref failureReason))
                                    replied = true;
                                if (failureReason != null) break;
                            }
                            // TLV Type 3: Result TLV
                            else if (tlv.Type == FastTlvType.Result)
                            {
                                if (ProcessResultTlv("FAST", tlv.Value, respStream, phase2Completed, ref innerSuccess, ref failureReason))
                                    replied = true;
                                break;
                            }
                            // TLV Type 12: Crypto-Binding TLV
                            else if (tlv.Type == FastTlvType.CryptoBinding && tlv.Value.Length >= 56)
                            {
                                Progress.Log("FAST", PState.Ok, "Crypto-Binding TLV を受信しました。Crypto-Binding レスポンスを送信");
                                byte[] bindingResp = new byte[tlv.Value.Length];
                                Buffer.BlockCopy(tlv.Value, 0, bindingResp, 0, tlv.Value.Length);
                                bindingResp[3] = 2; // SubType: Response
                                bindingResp[35] |= 0x01; // Nonce bit 0 = 1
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

            return RunInnerTlsPump("EAP-FAST", innerTask, vStream, curEapId, () => innerSuccess, () => failureReason);
        }
    }
}
