// TlsContext.cs - TLS コンテキスト (SslStream + TLS 1.3 / 1.2 サポート)

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace RadiusTest
{
    // ------------------------------------------------------------------
    // TLS コンテキスト (SslStream + TLS 1.3 / 1.2 サポート)
    // ------------------------------------------------------------------
    public class TlsContext
    {
        public Options O;
        public X509Certificate2? ClientCert;
        public List<X509Certificate2> CaCerts = new List<X509Certificate2>();
        public string Phase;

        public TlsContext(Options o, string phase = "TLS")
        {
            O = o; Phase = phase;
        }

        public void Load()
        {
            if (O.CertFile != null || O.Thumb != null || O.CertSubject != null)
            {
                ClientCert = CertHelper.LoadClientCertificate(O);
                CertHelper.DescribeCertificate(ClientCert, "INIT");
            }
            foreach (var f in O.CaFiles)
            {
                if (!File.Exists(f)) throw new FileNotFoundException($"CA 証明書ファイルが見つかりません: {f}");
                var ca = X509CertificateLoader.LoadCertificateFromFile(f);
                CaCerts.Add(ca);
                Progress.Info("INIT", $"信頼する CA 証明書を読み込みました: {ca.Subject} (ファイル: {Path.GetFileName(f)})");
            }
        }

        public SslProtocols GetProtocols()
        {
#pragma warning disable SYSLIB0039
            return O.Tls switch
            {
                "1.3" => SslProtocols.Tls13,
                "1.2" => SslProtocols.Tls12,
                "1.1" => SslProtocols.Tls11,
                "1.0" => SslProtocols.Tls,
                _ => SslProtocols.Tls12 | SslProtocols.Tls13
            };
#pragma warning restore SYSLIB0039
        }

        public bool ValidateServerCertificate(object sender, X509Certificate? cert, X509Chain? chain, SslPolicyErrors errors)
        {
            if (O.Insecure)
            {
                if (errors != SslPolicyErrors.None)
                    Progress.Info(Phase, $"サーバー証明書検証警告: {errors} (-insecure オプションにより無視)");
                return true;
            }

            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) && O.NoNameCheck)
            {
                Progress.Info(Phase, "サーバー証明書ホスト名不一致を無視しました (-nonamecheck)");
                errors &= ~SslPolicyErrors.RemoteCertificateNameMismatch;
            }

            if (CaCerts.Count > 0 && chain != null && cert != null)
            {
                // .NET 10 CustomTrustStore: システムのルートストアではなく指定された CA 証明書群のみを信頼アンカーとして厳格検証
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Clear();
                foreach (var ca in CaCerts)
                {
                    chain.ChainPolicy.CustomTrustStore.Add(ca);
                    chain.ChainPolicy.ExtraStore.Add(ca);
                }
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                if (O.NoNameCheck)
                {
                    chain.ChainPolicy.VerificationFlags |= X509VerificationFlags.IgnoreInvalidName;
                }

                using var serverCert = new X509Certificate2(cert);
                if (chain.Build(serverCert))
                {
                    errors &= ~SslPolicyErrors.RemoteCertificateChainErrors;
                }
            }

            return errors == SslPolicyErrors.None;
        }

        public X509Certificate? SelectClientCertificate(object sender, string targetHost, X509CertificateCollection localCerts, X509Certificate? remoteCert, string[] acceptableIssuers)
        {
            return ClientCert;
        }

        /// <summary>
        /// TLS ハンドシェイク確立後のプロトコル・暗号スイート・サーバー証明書・相互認証状態をログ出力します。
        /// </summary>
        public void LogNegotiatedState(SslStream ssl, string headlinePrefix)
        {
            Progress.Log(Phase, PState.Ok, $"{headlinePrefix}: {ssl.SslProtocol}, 暗号スイート {ssl.NegotiatedCipherSuite}", "Supplicant <--> RADIUS");

            if (ssl.RemoteCertificate != null)
            {
                using var sc = new X509Certificate2(ssl.RemoteCertificate);
                Progress.Info(Phase, $"サーバー証明書: {sc.Subject} (発行者: {sc.Issuer})");
            }
            if (ssl.IsMutuallyAuthenticated)
            {
                Progress.Info(Phase, "相互 TLS 確立（サーバーがクライアント証明書を受入）");
            }
        }
    }
}
