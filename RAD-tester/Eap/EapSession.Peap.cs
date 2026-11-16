// EapSession.Peap.cs - PEAP 内部 MS-CHAPv2 / GTC 認証

using System;
using System.Net.Security;
using System.Text;
using System.Threading.Tasks;

namespace RadiusTest
{
    public partial class EapSession
    {
        // --------------------------------------------------------------
        // PEAP 内部 MS-CHAPv2 認証 (MS-PEAP / PEAPv0 / RFC 2759)
        // --------------------------------------------------------------
        private int RunPeapInner(SslStream ssl, EapTlsTransportStream vStream, byte curEapId)
        {
            string peapDesc = _o.Eap == "peapv1" ? "PEAPv1 (Cisco / EAP-GTC)" : "PEAPv0 (MS / MS-CHAPv2)";
            Progress.Log("BUILD", PState.Ok, $"{peapDesc} 内部認証を開始します: ユーザー=\"{_o.User}\"...");

            bool innerSuccess = false;
            bool phase2Completed = false;
            bool gtcSent = false;
            string? expectedAuthResp = null;
            string? failureReason = null;

            vStream.PrepareForInnerTask();

            // SslStream 上の内部 EAP プロトコルをバックグラウンドタスクで実行
            var innerTask = Task.Run(() =>
            {
                try
                {
                    while (true)
                    {
                        byte[] chunk = ReadTlsChunk(ssl);
                        if (chunk.Length == 0) break;

                        // ケース 1: サーバーが EAP-Request / Identity を送信 (Code=1, Type=1)
                        if (chunk[0] == EapCode.Request && chunk.Length >= 5 && chunk[4] == EapType.Identity)
                        {
                            byte id = chunk[1];
                            Progress.Log("PEAP", PState.Ok, $"内部 EAP-Request 受信 id={id} タイプ=Identity");
                            Progress.Log("PEAP", PState.Ok, $"内部 PEAPv0 Identity 応答を送信: ユーザー=\"{_o.User}\"");

                            // MS-PEAP (PEAPv0) では Identity レスポンスは 4 バイトヘッダなしで直接 Type=1 から開始
                            byte[] userBytes = Encoding.UTF8.GetBytes(_o.User!);
                            byte[] idRespData = new byte[1 + userBytes.Length];
                            idRespData[0] = EapType.Identity;
                            Buffer.BlockCopy(userBytes, 0, idRespData, 1, userBytes.Length);
                            ssl.Write(idRespData, 0, idRespData.Length);
                            ssl.Flush();
                        }
                        // ケース 2a: サーバーが内部 EAP-GTC を送信 (Type=6)
                        else if (chunk[0] == EapType.Gtc && chunk.Length >= 1)
                        {
                            string prompt = chunk.Length > 1 ? Printer.SanitizeControlChars(Encoding.UTF8.GetString(chunk, 1, chunk.Length - 1)) : "";
                            Progress.Log("PEAP", PState.Ok, $"内部 EAP-GTC チャレンジ: \"{prompt}\"");

                            byte[] passBytes = Encoding.UTF8.GetBytes(_o.Pass ?? "");
                            byte[] gtcRespData = new byte[1 + passBytes.Length];
                            gtcRespData[0] = EapType.Gtc;
                            Buffer.BlockCopy(passBytes, 0, gtcRespData, 1, passBytes.Length);

                            Progress.Log("PEAP", PState.Ok, "内部 EAP-GTC レスポンスを送信");
                            ssl.Write(gtcRespData, 0, gtcRespData.Length);
                            ssl.Flush();
                            gtcSent = true;
                        }
                        // ケース 2b: サーバーが EAP-MSCHAPv2 を送信 (Type=26)
                        else if (chunk[0] == EapType.MsChapV2 && chunk.Length >= 5)
                        {
                            byte opCode = chunk[1];
                            byte mschapId = chunk[2];
                            int msLen = (chunk[3] << 8) | chunk[4];

                            if (opCode == 1) // チャレンジ
                            {
                                if (chunk.Length < 6) break;
                                int valSize = chunk[5];
                                if (valSize < 16 || chunk.Length < 6 + valSize) break;

                                Progress.Log("PEAP", PState.Ok, $"内部 EAP-MSCHAPv2 チャレンジ受信 (id={mschapId}, 長さ={msLen})");

                                byte[] authChallenge = new byte[16];
                                Buffer.BlockCopy(chunk, 6, authChallenge, 0, 16);

                                byte[] respData = BuildInnerMsChapv2Response(mschapId, authChallenge, out expectedAuthResp, includeTypePrefix: true);

                                Progress.Log("PEAP", PState.Ok, "内部 EAP-MSCHAPv2 レスポンスを送信 (NT-Response 24 バイト)");
                                ssl.Write(respData, 0, respData.Length);
                                ssl.Flush();
                            }
                            else if (opCode == 3) // サーバー認証成功
                            {
                                int strLen = Math.Max(0, Math.Min(msLen - 5, chunk.Length - 5));
                                string succStr = strLen > 0 ? Encoding.ASCII.GetString(chunk, 5, strLen) : "";

                                if (!VerifyInnerMsChapv2Success("PEAP", succStr, expectedAuthResp, out failureReason))
                                {
                                    break;
                                }

                                phase2Completed = true;

                                // 成功 ACK を返信 (OpCode 3)
                                byte[] ackData = new byte[5] { EapType.MsChapV2, 3, mschapId, 0, 4 };
                                ssl.Write(ackData, 0, ackData.Length);
                                ssl.Flush();
                            }
                            else if (opCode == 4) // 認証失敗
                            {
                                int strLen = Math.Max(0, Math.Min(msLen - 5, chunk.Length - 5));
                                string errStr = strLen > 0 ? Printer.SanitizeControlChars(Encoding.ASCII.GetString(chunk, 5, strLen)) : "";
                                string errNote = errStr.IndexOf("E=691", StringComparison.OrdinalIgnoreCase) >= 0
                                    ? " (パスワード誤りまたはユーザーが存在しません)"
                                    : "";
                                Progress.Log("PEAP", PState.Fail, $"内部 MS-CHAPv2 認証失敗: \"{errStr}\"{errNote}");
                                failureReason = errStr;
                                break;
                            }
                        }
                        // ケース 3: サーバーが EAP-TLV Result (Type 33) を送信
                        else if (chunk[0] == EapCode.Request && chunk.Length >= 11 && chunk[4] == EapType.Tlv)
                        {
                            byte tlvId = chunk[1];
                            byte result = chunk[10];
                            if (result == TlvResult.Success)
                            {
                                // CVE-2023-52160 対策: Phase 2 認証が未完了のまま送られた Result-TLV (Success) を拒否
                                if (!phase2Completed && !gtcSent)
                                {
                                    Progress.Log("PEAP", PState.Fail, "脆弱性検知 (CVE-2023-52160 類似): Phase 2 認証が完了する前に Result-TLV (Success) を受信しました。認証を拒否します。");
                                    failureReason = "Premature Result-TLV without Phase 2 authentication (CVE-2023-52160 bypass attempt)";
                                    break;
                                }

                                Progress.Log("PEAP", PState.Ok, "内部 EAP-TLV (Success) を受信しました。Result-TLV ACK を返信");
                                byte[] tlvResp = new byte[11] { EapCode.Response, tlvId, 0, 11, EapType.Tlv, 0x80, (byte)FastTlvType.Result, 0, 2, 0, 1 };
                                ssl.Write(tlvResp, 0, 11);
                                ssl.Flush();

                                innerSuccess = true;
                                break;
                            }
                            else
                            {
                                Progress.Log("PEAP", PState.Fail, $"内部 EAP-TLV (Failure) を受信しました (result={result})");
                                failureReason = $"TLV failure code {result}";
                                break;
                            }
                        }
                        // ケース 4: 標準 EAP-Success (Code 3)
                        else if (chunk[0] == EapCode.Success)
                        {
                            // CVE-2023-52160 対策: Phase 2 認証が未完了のまま送られた EAP-Success を拒否
                            if (!phase2Completed && !gtcSent)
                            {
                                Progress.Log("PEAP", PState.Fail, "脆弱性検知 (CVE-2023-52160 類似): Phase 2 認証が完了する前に EAP-Success を受信しました。認証を拒否します。");
                                failureReason = "Premature EAP-Success without Phase 2 authentication (CVE-2023-52160 bypass attempt)";
                                break;
                            }
                            innerSuccess = true;
                            break;
                        }
                        else
                        {
                            Progress.Log("PEAP", PState.Warn, $"未対応の内部 PEAP チャンクを受信しました: {BitConverter.ToString(chunk)}");
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (!innerSuccess) failureReason = ex.Message;
                }
            });

            return RunInnerTlsPump("PEAP", innerTask, vStream, curEapId, () => innerSuccess, () => failureReason);
        }
    }
}
