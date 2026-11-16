// RadSecTransport.cs - RadSec (RADIUS over TCP/TLS) トランスポート

using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace RadiusTest
{
    public class RadSecTransport : ITransport
    {
        private TcpClient? _tcp;
        private SslStream? _ssl;
        private readonly Options _o;
        private readonly TlsContext _tls;

        public RadSecTransport(Options o, TlsContext tls) { _o = o; _tls = tls; }

        public bool Open(IPEndPoint ep)
        {
            try
            {
                _tcp = new TcpClient(ep.AddressFamily);
                var connectTask = _tcp.ConnectAsync(ep.Address, ep.Port);
                if (!connectTask.Wait(_o.Timeout * 1000))
                {
                    Progress.Log("CONNECT", PState.Fail, $"TCP 接続がタイムアウトしました ({_o.Timeout}秒)", "Supplicant --> RADIUS");
                    return false;
                }
                Progress.Log("CONNECT", PState.Ok, $"TCP 接続確立: ローカル {_tcp.Client.LocalEndPoint} -> サーバー {ep}", "Supplicant --> RADIUS");
            }
            catch (AggregateException aex)
            {
                Exception ex = aex.InnerException ?? aex;
                Progress.Log("CONNECT", PState.Fail, $"TCP 接続に失敗しました: {ex.Message}", "Supplicant --> RADIUS");
                return false;
            }
            catch (Exception ex)
            {
                Progress.Log("CONNECT", PState.Fail, $"TCP 接続に失敗しました: {ex.Message}", "Supplicant --> RADIUS");
                return false;
            }

            try
            {
                _ssl = new SslStream(_tcp.GetStream(), false, _tls.ValidateServerCertificate, _tls.SelectClientCertificate);
                string targetHost = _o.Sni ?? _o.Server ?? ep.Address.ToString();
                // IPv6 リンクローカルアドレスの場合、スコープ ID (例: %78) をホスト名から除去
                if (targetHost.Contains('%')) targetHost = targetHost.Split('%')[0];
                var certs = _tls.ClientCert != null ? new X509CertificateCollection { _tls.ClientCert } : null;

                _ssl.AuthenticateAsClient(targetHost, certs, _tls.GetProtocols(), false);
                _tls.LogNegotiatedState(_ssl, "TLS ハンドシェイク完了");
                return true;
            }
            catch (Exception ex)
            {
                Progress.Log("TLS", PState.Fail, $"TLS ハンドシェイクに失敗しました: {ex.Message}", "Supplicant <--> RADIUS");
                return false;
            }
        }

        public IPEndPoint? LocalEndPoint => _tcp?.Client?.LocalEndPoint as IPEndPoint;

        public void Send(byte[] data)
        {
            _ssl?.Write(data, 0, data.Length);
            _ssl?.Flush();
        }

        public byte[]? Receive(int timeoutMs)
        {
            if (_ssl == null || _tcp == null) return null;
            _tcp.ReceiveTimeout = timeoutMs;

            byte[] header = new byte[4];
            try
            {
                _ssl.ReadExactly(header, 0, 4);
                int pktLen = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2, 2));
                if (pktLen < 20 || pktLen > 4096) throw new InvalidDataException($"無効な RADIUS パケット長です: {pktLen}");

                byte[] buf = new byte[pktLen];
                Buffer.BlockCopy(header, 0, buf, 0, 4);
                if (pktLen > 4)
                {
                    _ssl.ReadExactly(buf, 4, pktLen - 4);
                }
                return buf;
            }
            catch (EndOfStreamException)
            {
                return null;
            }
            catch (IOException ex) when (ex.InnerException is SocketException se && (se.SocketErrorCode == SocketError.TimedOut || se.SocketErrorCode == SocketError.ConnectionReset))
            {
                return null;
            }
            catch (SocketException se) when (se.SocketErrorCode == SocketError.TimedOut || se.SocketErrorCode == SocketError.ConnectionReset)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                Progress.Log("RECV", PState.Fail, $"RadSec 接続エラー: {ex.Message}", "Supplicant <-- RADIUS");
                return null;
            }
        }

        public void Close()
        {
            try { _ssl?.Close(); } catch { }
            try { _tcp?.Close(); } catch { }
            _ssl = null; _tcp = null;
        }

        public void Dispose() => Close();
    }
}
