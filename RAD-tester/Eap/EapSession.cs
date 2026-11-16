// EapSession.cs - EAP セッションマネージャー (共通処理: RADIUS 送受信 / TLS 断片化) (.NET 10)
//
// 対応方式:
//   - EAP-TLS (RFC 5216): クライアント証明書による相互 TLS 認証
//   - EAP-TTLS (RFC 5281): TLS トンネル + 内部 Diameter AVP (Inner PAP) 認証
//   - PEAP (MS-PEAP / PEAPv0 / RFC 2759): TLS トンネル + 内部 MS-CHAPv2 認証
//   - EAP-GTC (RFC 3748): チャレンジプロンプトに対するトークン / パスワード認証
//   - EAP-FAST (RFC 4851): TLS トンネル + 内部 TLV / MS-CHAPv2 認証
//   - EAP-TEAP (RFC 7170): 次世代 TLS トンネル + 内部 TLV / Basic-Password-Auth / MS-CHAPv2 認証

using System;
using System.Diagnostics;
using System.IO;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RadiusTest
{
    // ------------------------------------------------------------------
    // EAP セッションマネージャー
    // ------------------------------------------------------------------
    public partial class EapSession
    {
        private readonly Options _o;
        private readonly ITransport _transport;
        private readonly byte[] _secret;
        private readonly TlsContext? _tlsCtx;
        private readonly byte _eapMethodType; // 6=GTC, 13=EAP-TLS, 21=EAP-TTLS, 25=PEAP, 43=FAST, 55=TEAP
        private readonly string _methodName;

        private byte _radiusId;
        private byte[]? _state;
        private readonly byte[] _reqAuth = new byte[16];

        public EapSession(Options o, ITransport transport, byte[] secret, TlsContext? tlsCtx)
        {
            _o = o;
            _transport = transport;
            _secret = secret;
            _tlsCtx = tlsCtx;

            _eapMethodType = _o.Eap switch
            {
                "gtc" => EapType.Gtc,
                "fast" => EapType.Fast,
                "teap" => EapType.Teap,
                "peap" or "peapv0" or "peapv1" => EapType.Peap,
                "ttls" => EapType.Ttls,
                _ => EapType.Tls
            };
            _methodName = _eapMethodType switch
            {
                EapType.Gtc => "EAP-GTC",
                EapType.Fast => "EAP-FAST",
                EapType.Teap => "EAP-TEAP",
                EapType.Peap => _o.Eap == "peapv1" ? "PEAPv1" : "PEAPv0",
                EapType.Ttls => "EAP-TTLS",
                _ => "EAP-TLS"
            };

            _radiusId = (byte)RandomNumberGenerator.GetInt32(0, 256);
            RandomNumberGenerator.Fill(_reqAuth);
        }

        private static void AddEapMessage(RadiusPacket req, byte[] eapBytes)
        {
            int offset = 0;
            while (offset < eapBytes.Length)
            {
                int chunkLen = Math.Min(253, eapBytes.Length - offset);
                byte[] chunk = new byte[chunkLen];
                Buffer.BlockCopy(eapBytes, offset, chunk, 0, chunkLen);
                req.Attrs.Add(new RadiusAttr(RadiusAttrType.EapMessage, chunk));
                offset += chunkLen;
            }
        }

        private string GetOuterUser() => !string.IsNullOrWhiteSpace(_o.OuterId) ? _o.OuterId : (_o.User ?? "");

        /// <summary>
        /// EAP TLS フラグバイトに含めるプロトコルバージョン (PEAPv1 / EAP-FAST / EAP-TEAP は 0x01、それ以外は 0x00)
        /// </summary>
        private byte GetEapVersionFlag() =>
            (_eapMethodType == EapType.Fast || _eapMethodType == EapType.Teap || _o.Eap == "peapv1")
                ? EapTlsFlags.Version1
                : EapTlsFlags.Version0;

        private RadiusPacket BuildRadiusEapRequest(byte[] eapBytes)
        {
            // RFC 2865 / RFC 3579: パケット (Identifier) ごとに毎回暗号学的に安全な乱数で Request Authenticator を更新
            RandomNumberGenerator.Fill(_reqAuth);

            var req = new RadiusPacket
            {
                Code = RadiusCode.AccessRequest,
                Identifier = _radiusId,
                Authenticator = _reqAuth
            };

            // 外側 (匿名) ユーザー名
            req.Attrs.Add(new RadiusAttr(RadiusAttrType.UserName, Encoding.UTF8.GetBytes(GetOuterUser())));

            // EAP-Message 属性 (Type 79)
            AddEapMessage(req, eapBytes);

            // State 属性 (Challenge で返却された場合)
            if (_state != null) req.Attrs.Add(new RadiusAttr(RadiusAttrType.State, _state));

            // 標準 RADIUS 属性・Message-Authenticator (Type 80 必須)・追加属性
            Runner.AddStandardNasAndExtraAttrs(req, _o, _transport.LocalEndPoint?.Address, forceMsgAuth: true);

            return req;
        }

        private RadiusPacket? ExchangeRadius(RadiusPacket req)
        {
            var (resp, _) = Runner.SendAndReceivePacket(
                _transport, req, _secret, _o,
                sendLabel: $"Access-Request ({_methodName})",
                sendFlow: "Supplicant --> RADIUS",
                defaultRecvFlow: "Supplicant <-- RADIUS",
                verifyFlow: "Supplicant",
                useAuthenticatorFlowOnFinalResponse: true,
                requireMessageAuth: true);

            if (resp == null) return null;

            _state = resp.Get(RadiusAttrType.State);
            _radiusId++;
            return resp;
        }

        // 送信 TLS ペイロードを自動フラグメンテーションしてサーバーへ送信
        private EapPacket? SendTlsPayload(byte eapId, byte[] tlsBytes)
        {
            int totalLen = tlsBytes.Length;
            int mtu = _o.EapMtu;
            int offset = 0;
            bool isFirst = true;

            while (true)
            {
                int maxChunk = isFirst ? (mtu - 10) : (mtu - 6);
                int chunkLen = Math.Min(maxChunk, totalLen - offset);
                bool more = (offset + chunkLen) < totalLen;

                byte flags = GetEapVersionFlag();
                if (isFirst) flags |= EapTlsFlags.LengthIncluded;
                if (more) flags |= EapTlsFlags.MoreFragments;

                using var ms = new MemoryStream();
                ms.WriteByte(flags);
                if (isFirst)
                {
                    ms.WriteByte((byte)(totalLen >> 24));
                    ms.WriteByte((byte)(totalLen >> 16));
                    ms.WriteByte((byte)(totalLen >> 8));
                    ms.WriteByte((byte)totalLen);
                }
                ms.Write(tlsBytes, offset, chunkLen);
                offset += chunkLen;
                isFirst = false;

                var eapResp = new EapPacket
                {
                    Code = EapCode.Response,
                    Identifier = eapId,
                    Type = _eapMethodType,
                    Data = ms.ToArray()
                };

                var radiusReq = BuildRadiusEapRequest(eapResp.Encode());
                var radiusResp = ExchangeRadius(radiusReq);
                if (radiusResp == null) return null;

                byte[] eapRaw = radiusResp.Concat(RadiusAttrType.EapMessage);
                var inEap = EapPacket.Parse(eapRaw, 0, eapRaw.Length);
                if (inEap == null)
                {
                    Progress.Log("EAP", PState.Fail, "サーバー応答内に有効な EAP パケットが存在しません。");
                    return null;
                }

                if (!more)
                {
                    return inEap;
                }

                // 送信側フラグメンテーション継続時の ACK 受信
                eapId = inEap.Identifier;
            }
        }

        private const int MaxTlsFragments = 64;
        private const int MaxTlsPayloadSize = 65536;

        // サーバーからのフラグメント化された TLS ペイロードを受信・再構築
        private (byte[] TlsData, byte NextEapId)? ReceiveTlsPayload(EapPacket firstPacket)
        {
            var eapPkt = firstPacket;
            using var assembledStream = new MemoryStream();
            int expectedLen = -1;
            int fragCount = 0;

            while (true)
            {
                if (++fragCount > MaxTlsFragments)
                {
                    Progress.Log("EAP", PState.Fail, $"EAP TLS フラグメント数が上限 ({MaxTlsFragments} 回) を超えました (無限ループ防止)。");
                    return null;
                }

                if (eapPkt.Code != EapCode.Request)
                {
                    return (assembledStream.ToArray(), eapPkt.Identifier);
                }

                byte[] data = eapPkt.Data;
                if (data.Length == 0)
                {
                    Progress.Log("EAP", PState.Fail, "EAP メッセージ内の TLS ペイロードが空です。");
                    return null;
                }

                byte flags = data[0];
                bool hasLength = (flags & EapTlsFlags.LengthIncluded) != 0;
                bool more = (flags & EapTlsFlags.MoreFragments) != 0;

                int off = 1;
                if (hasLength)
                {
                    if (data.Length < 5)
                    {
                        Progress.Log("EAP", PState.Fail, "EAP TLS ヘッダに Length フラグが含まれていますが、データ長が不足しています。");
                        return null;
                    }
                    expectedLen = (data[1] << 24) | (data[2] << 16) | (data[3] << 8) | data[4];
                    if (expectedLen < 0 || expectedLen > MaxTlsPayloadSize)
                    {
                        Progress.Log("EAP", PState.Fail, $"EAP TLS 宣言長 ({expectedLen} バイト) が安全上限 ({MaxTlsPayloadSize} バイト) を超えています。");
                        return null;
                    }
                    off = 5;
                }

                if (off < data.Length)
                {
                    int chunkLen = data.Length - off;
                    if (assembledStream.Length + chunkLen > MaxTlsPayloadSize)
                    {
                        Progress.Log("EAP", PState.Fail, $"EAP TLS 累積ペイロードが上限 ({MaxTlsPayloadSize} バイト) を超えました。");
                        return null;
                    }
                    assembledStream.Write(data, off, chunkLen);
                }

                if (!more)
                {
                    return (assembledStream.ToArray(), eapPkt.Identifier);
                }

                // サーバーのフラグメントに対する ACK 送信 (空の EAP-Response)
                byte ackFlags = GetEapVersionFlag();
                var ackResp = new EapPacket
                {
                    Code = EapCode.Response,
                    Identifier = eapPkt.Identifier,
                    Type = _eapMethodType,
                    Data = new byte[] { ackFlags }
                };

                var radiusReq = BuildRadiusEapRequest(ackResp.Encode());
                var radiusResp = ExchangeRadius(radiusReq);
                if (radiusResp == null) return null;

                byte[] eapRaw = radiusResp.Concat(RadiusAttrType.EapMessage);
                var nextPkt = EapPacket.Parse(eapRaw, 0, eapRaw.Length);
                if (nextPkt == null)
                {
                    Progress.Log("EAP", PState.Fail, "フラグメント ACK 後の応答に EAP パケットがありません。");
                    return null;
                }
                eapPkt = nextPkt;
            }
        }

        // ------------------------------------------------------------------
        // EAP 認証実行メインフロー
        // ------------------------------------------------------------------
        public int Run()
        {
            Progress.Log("BUILD", PState.Ok, $"{_methodName} 認証を開始します: ユーザー=\"{_o.User}\"...", "Supplicant --> RADIUS");

            // ステップ 1: 初期 EAP-Response/Identity を送信
            string outerUser = GetOuterUser();
            var idResp = new EapPacket
            {
                Code = EapCode.Response,
                Identifier = 1,
                Type = EapType.Identity,
                Data = Encoding.UTF8.GetBytes(outerUser)
            };

            Progress.Log("BUILD", PState.Ok, $"初期 EAP-Response/Identity を送信: ユーザー=\"{outerUser}\"", "Supplicant --> RADIUS");
            var radiusReq = BuildRadiusEapRequest(idResp.Encode());
            var radiusResp = ExchangeRadius(radiusReq);
            if (radiusResp == null) return 4;

            if (radiusResp.Code == RadiusCode.AccessAccept)
            {
                // CVE-2023-52160 対策: TLS ハンドシェイクおよび内部認証を一切行わずに返された Access-Accept を拒否
                Progress.Log("RESULT", PState.Fail, $"脆弱性検知 (CVE-2023-52160): {_methodName} 認証が開始される前に Access-Accept を受信しました。認証バイパス攻撃として拒否します。", "Authenticator <-- RADIUS");
                return 1;
            }
            if (radiusResp.Code == RadiusCode.AccessReject)
            {
                Progress.Log("RESULT", PState.Fail, "認証拒否: Access-Reject", "Authenticator <-- RADIUS");
                return 1;
            }

            byte[] eapBytes = radiusResp.Concat(RadiusAttrType.EapMessage);
            var serverEap = EapPacket.Parse(eapBytes, 0, eapBytes.Length);
            if (serverEap == null)
            {
                Progress.Log("EAP", PState.Fail, "サーバー応答内に EAP パケットが存在しません。", "Supplicant <-- RADIUS");
                return 4;
            }

            Progress.Log("EAP", PState.Ok, $"EAP-{EapPacket.CodeName(serverEap.Code)} 受信 id={serverEap.Identifier} タイプ={EapPacket.TypeName(serverEap.Type)}", "Supplicant <-- RADIUS");

            // サーバー提案の EAP Type が不一致の場合、EAP-NAK で希望方式を要求
            if (serverEap.Type != _eapMethodType)
            {
                Progress.Log("EAP", PState.Info, $"サーバー提案 EAP タイプ: {EapPacket.TypeName(serverEap.Type)} ({serverEap.Type})。EAP-NAK を送信して {_methodName} ({_eapMethodType}) を要求", "Supplicant --> RADIUS");
                var nakResp = new EapPacket
                {
                    Code = EapCode.Response,
                    Identifier = serverEap.Identifier,
                    Type = EapType.Nak,
                    Data = new byte[] { _eapMethodType }
                };

                var nakReq = BuildRadiusEapRequest(nakResp.Encode());
                var nakRespRadius = ExchangeRadius(nakReq);
                if (nakRespRadius == null) return 4;

                byte[] nakEapBytes = nakRespRadius.Concat(RadiusAttrType.EapMessage);
                serverEap = EapPacket.Parse(nakEapBytes, 0, nakEapBytes.Length);
                if (serverEap == null)
                {
                    Progress.Log("EAP", PState.Fail, "EAP-NAK 送信後に EAP パケットを受信できませんでした。", "Supplicant <-- RADIUS");
                    return 4;
                }

                Progress.Log("EAP", PState.Ok, $"EAP-{EapPacket.CodeName(serverEap.Code)} 受信 id={serverEap.Identifier} タイプ={EapPacket.TypeName(serverEap.Type)}", "Supplicant <-- RADIUS");
                if (serverEap.Type != _eapMethodType)
                {
                    Progress.Log("EAP", PState.Fail, $"サーバーは {_methodName} をサポートしていません（{EapPacket.TypeName(serverEap.Type)} で応答）", "Supplicant <-- RADIUS");
                    return 4;
                }
            }

            // GTC は TLS トンネルを使用せず直接認証
            if (_eapMethodType == EapType.Gtc)
            {
                return RunGtc(serverEap);
            }

            // TLS ベース方式 (EAP-TLS, EAP-TTLS, PEAP, EAP-FAST, EAP-TEAP) の Start (S) フラグ確認
            if (serverEap.Data.Length == 0)
            {
                Progress.Log("EAP", PState.Fail, $"サーバー EAP-{_methodName} のデータが空です (Flags フィールド欠落)");
                return 4;
            }
            if ((serverEap.Data[0] & EapTlsFlags.Start) == 0)
            {
                Progress.Log("EAP", PState.Fail, $"サーバー EAP-{_methodName} に Start フラグが含まれていません (Flags=0x{serverEap.Data[0]:x2})");
                return 4;
            }

            if (_tlsCtx == null)
            {
                Progress.Log("TLS", PState.Fail, $"{_methodName} には TLS コンテキストが必要です。");
                return 2;
            }

            Progress.Log("TLS", PState.Ok, $"{_methodName} 開始フラグ (Start) を検出しました。仮想ストリーム上で TLS ハンドシェイクを開始");

            using var vStream = new EapTlsTransportStream();
            using var ssl = new SslStream(vStream, false, _tlsCtx.ValidateServerCertificate, _tlsCtx.SelectClientCertificate);

            string targetHost = _o.Sni ?? _o.Server ?? "radius.local";
            var clientCerts = _tlsCtx.ClientCert != null ? new X509CertificateCollection { _tlsCtx.ClientCert } : null;

            var authTask = ssl.AuthenticateAsClientAsync(targetHost, clientCerts, _tlsCtx.GetProtocols(), false);
            _ = authTask.ContinueWith(_ => vStream.NotifyCompleted());
            byte curEapId = serverEap.Identifier;

            // TLS ハンドシェイクの送受信ループ
            while (!authTask.IsCompleted)
            {
                byte[] outgoingTls = vStream.WaitAndExtractOutgoingTls(() => authTask.IsCompleted, 1000);

                if (outgoingTls.Length > 0)
                {
                    Progress.Log("TLS", PState.Ok, $"TLS レコードペイロード ({outgoingTls.Length} バイト) を EAP 経由で送信", "Supplicant --> RADIUS");
                    var nextEap = SendTlsPayload(curEapId, outgoingTls);
                    if (nextEap == null)
                    {
                        Progress.Log("EAP", PState.Fail, "EAP TLS ペイロードの交換に失敗しました。", "Supplicant <-- RADIUS");
                        return 4;
                    }

                    if (nextEap.Code == EapCode.Success)
                    {
                        if (_eapMethodType != EapType.Tls || !authTask.IsCompletedSuccessfully)
                        {
                            Progress.Log("RESULT", PState.Fail, $"脆弱性検知 (CVE-2023-52160): {_methodName} の TLS ハンドシェイクまたは内部認証が完了する前に EAP-Success を受信しました。認証を拒否します。", "Authenticator <-- RADIUS");
                            return 1;
                        }
                        Progress.Log("RESULT", PState.Ok, "認証成功: Access-Accept (EAP-Success)", "Authenticator <-- RADIUS");
                        return 0;
                    }
                    if (nextEap.Code == EapCode.Failure)
                    {
                        Progress.Log("RESULT", PState.Fail, "認証拒否: Access-Reject (EAP-Failure)", "Authenticator <-- RADIUS");
                        return 1;
                    }

                    var serverTlsResult = ReceiveTlsPayload(nextEap);
                    if (serverTlsResult == null)
                    {
                        Progress.Log("TLS", PState.Fail, "サーバーからの受信 TLS レコードの再構築に失敗しました。", "Supplicant <-- RADIUS");
                        return 4;
                    }

                    curEapId = serverTlsResult.Value.NextEapId;
                    vStream.FeedIncomingTls(serverTlsResult.Value.TlsData);
                }
                else if (authTask.IsFaulted)
                {
                    break;
                }
            }

            if (authTask.IsFaulted)
            {
                Exception ex = authTask.Exception?.InnerException ?? authTask.Exception!;
                Progress.Log("TLS", PState.Fail, $"TLS ハンドシェイクエラー: {ex.Message}", "Supplicant <--> RADIUS");
                return 3;
            }

            _tlsCtx.LogNegotiatedState(ssl, "TLS トンネル確立完了! プロトコル");

            // 各方式の内部認証処理
            return _eapMethodType switch
            {
                EapType.Tls => SendFinalTlsAndWaitAccept("EAP-TLS", vStream, curEapId),
                EapType.Peap => RunPeapInner(ssl, vStream, curEapId),
                EapType.Fast => RunFastInner(ssl, vStream, curEapId),
                EapType.Teap => RunTeapInner(ssl, vStream, curEapId),
                _ => RunTtlsInner(ssl, vStream, curEapId)
            };
        }

        /// <summary>
        /// トンネル型 EAP (PEAP / EAP-FAST / EAP-TEAP) 共通の内部 TLS レコード送受信仲介ループ。
        /// CVE-2023-52160 対策 (内部認証未完了時の早期 Accept 遮断) を全方式に一貫適用します。
        /// </summary>
        private int RunInnerTlsPump(
            string label,
            Task innerTask,
            EapTlsTransportStream vStream,
            byte initialEapId,
            Func<bool> isInnerSuccess,
            Func<string?> getFailureReason)
        {
            _ = innerTask.ContinueWith(_ => vStream.NotifyCompleted());
            byte lastServerEapId = initialEapId;
            byte ackFlags = GetEapVersionFlag();

            while (!innerTask.IsCompleted)
            {
                byte[] outgoingTls = vStream.WaitAndExtractOutgoingTls(() => innerTask.IsCompleted, 600);

                if (outgoingTls.Length > 0)
                {
                    var nextEap = SendTlsPayload(lastServerEapId, outgoingTls);
                    if (nextEap == null) break;
                    if (nextEap.Code == EapCode.Success)
                    {
                        if (!isInnerSuccess())
                        {
                            Progress.Log("RESULT", PState.Fail, $"脆弱性検知 (CVE-2023-52160 類似): 内部 {label} 認証が完了していない状態で EAP-Success を受信しました。認証を拒否します。", "Authenticator <-- RADIUS");
                            return 1;
                        }
                        Progress.Log("RESULT", PState.Ok, $"{label} 認証成功: Access-Accept", "Authenticator <-- RADIUS");
                        return 0;
                    }
                    if (nextEap.Code == EapCode.Failure)
                    {
                        Progress.Log("RESULT", PState.Fail, $"{label} 認証拒否: Access-Reject", "Authenticator <-- RADIUS");
                        return 1;
                    }

                    var rx = ReceiveTlsPayload(nextEap);
                    if (rx != null)
                    {
                        lastServerEapId = rx.Value.NextEapId;
                        vStream.FeedIncomingTls(rx.Value.TlsData);
                    }
                }
                else if (!innerTask.IsCompleted)
                {
                    // サーバーからの後続パケットを取得するための空 ACK
                    var ack = new EapPacket { Code = EapCode.Response, Identifier = lastServerEapId, Type = _eapMethodType, Data = new byte[] { ackFlags } };
                    var rResp = ExchangeRadius(BuildRadiusEapRequest(ack.Encode()));
                    if (rResp == null) break;
                    if (rResp.Code == RadiusCode.AccessAccept)
                    {
                        if (!isInnerSuccess())
                        {
                            Progress.Log("RESULT", PState.Fail, $"脆弱性検知 (CVE-2023-52160 類似): 内部 {label} 認証が完了していない状態で Access-Accept を受信しました。認証を拒否します。", "Authenticator <-- RADIUS");
                            return 1;
                        }
                        Progress.Log("RESULT", PState.Ok, $"{label} 認証成功: Access-Accept", "Authenticator <-- RADIUS");
                        return 0;
                    }
                    if (rResp.Code == RadiusCode.AccessReject)
                    {
                        Progress.Log("RESULT", PState.Fail, $"{label} 認証拒否: Access-Reject", "Authenticator <-- RADIUS");
                        return 1;
                    }

                    byte[] eapBytes = rResp.Concat(RadiusAttrType.EapMessage);
                    var inEap = EapPacket.Parse(eapBytes, 0, eapBytes.Length);
                    if (inEap != null)
                    {
                        var rx = ReceiveTlsPayload(inEap);
                        if (rx != null)
                        {
                            lastServerEapId = rx.Value.NextEapId;
                            vStream.FeedIncomingTls(rx.Value.TlsData);
                        }
                    }
                }
            }

            if (isInnerSuccess())
            {
                return SendFinalTlsAndWaitAccept(label, vStream, lastServerEapId);
            }

            string? reason = getFailureReason();
            Progress.Log("RESULT", PState.Fail, $"{label} 認証失敗{(reason != null ? ": " + reason : "")}", "Authenticator <-- RADIUS");
            return 1;
        }

        /// <summary>
        /// 残存する最終 TLS レコード (または空の完了 ACK) を送信し、サーバーからの EAP-Success / Access-Accept を待機します。
        /// EAP-TLS / EAP-TTLS / PEAP / EAP-FAST / EAP-TEAP の最終フェーズで共通利用されます。
        /// </summary>
        private int SendFinalTlsAndWaitAccept(string label, EapTlsTransportStream vStream, byte curEapId)
        {
            byte ackFlags = GetEapVersionFlag();
            byte[] finalTls = vStream.ExtractOutgoingTls();

            if (finalTls.Length > 0)
            {
                var finalEap = SendTlsPayload(curEapId, finalTls);
                if (finalEap != null)
                {
                    if (finalEap.Code == EapCode.Success)
                    {
                        Progress.Log("RESULT", PState.Ok, $"{label} 認証成功: Access-Accept", "Authenticator <-- RADIUS");
                        return 0;
                    }
                    if (finalEap.Code == EapCode.Failure)
                    {
                        Progress.Log("RESULT", PState.Fail, $"{label} 認証拒否: Access-Reject", "Authenticator <-- RADIUS");
                        return 1;
                    }
                    if (finalEap.Code == EapCode.Request)
                    {
                        curEapId = finalEap.Identifier;
                    }
                }
            }

            var ack = new EapPacket { Code = EapCode.Response, Identifier = curEapId, Type = _eapMethodType, Data = new byte[] { ackFlags } };
            var rResp = ExchangeRadius(BuildRadiusEapRequest(ack.Encode()));
            if (rResp != null)
            {
                if (rResp.Code == RadiusCode.AccessAccept)
                {
                    Progress.Log("RESULT", PState.Ok, $"{label} 認証成功: Access-Accept", "Authenticator <-- RADIUS");
                    return 0;
                }
                if (rResp.Code == RadiusCode.AccessReject)
                {
                    Progress.Log("RESULT", PState.Fail, $"{label} 認証拒否: Access-Reject", "Authenticator <-- RADIUS");
                    return 1;
                }
            }

            Progress.Log("RESULT", PState.Fail, $"{label} 完了 (Access-Accept 未受信)", "Authenticator <-- RADIUS");
            return 1;
        }

        private static byte[] ReadTlsChunk(SslStream ssl)
        {
            byte[] buf = new byte[4096];
            int r = ssl.Read(buf, 0, buf.Length);
            if (r <= 0) throw new EndOfStreamException();
            byte[] res = new byte[r];
            Buffer.BlockCopy(buf, 0, res, 0, r);
            return res;
        }
    }
}
