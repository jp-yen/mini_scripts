// EapTlsTransportStream.cs - SslStream 直結用の双方向メモリパイプストリーム

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace RadiusTest
{
    // ------------------------------------------------------------------
    // SslStream 直結用の双方向メモリパイプストリーム
    // ------------------------------------------------------------------
    public class EapTlsTransportStream : Stream
    {
        private readonly Queue<byte[]> _inQueue = new Queue<byte[]>();
        private readonly AutoResetEvent _dataAvailable = new AutoResetEvent(false);
        private readonly ManualResetEvent _outReady = new ManualResetEvent(false);
        private readonly MemoryStream _outBuffer = new MemoryStream();
        private readonly object _lock = new object();
        private bool _isDisposed;
        private bool _isWaitingForInput;
        private byte[]? _currentInChunk;
        private int _currentInOffset;

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            if (count == 0) return;
            lock (_lock)
            {
                if (_isDisposed) throw new ObjectDisposedException(nameof(EapTlsTransportStream));
                _outBuffer.Write(buffer, offset, count);
            }
        }

        private byte[] ExtractOutgoingTlsCore()
        {
            if (_outBuffer.Length == 0) return Array.Empty<byte>();
            byte[] bytes = _outBuffer.ToArray();
            _outBuffer.SetLength(0);
            return bytes;
        }

        public byte[] ExtractOutgoingTls()
        {
            lock (_lock)
            {
                return ExtractOutgoingTlsCore();
            }
        }

        public void PrepareForInnerTask()
        {
            lock (_lock)
            {
                if (_isDisposed) return;
                _isWaitingForInput = false;
                try { _outReady.Reset(); } catch { }
            }
        }

        public void NotifyCompleted()
        {
            lock (_lock)
            {
                if (_isDisposed) return;
                try { _outReady.Set(); } catch { }
            }
        }

        /// <summary>
        /// SslStream または内部 EAP タスクが書き込みを完了して次の Read 待機に入るか、
        /// タスクが完了するまでイベント駆動で待機し、送信すべき TLS ペイロードを取り出します。
        /// </summary>
        public byte[] WaitAndExtractOutgoingTls(Func<bool> isCompleted, int timeoutMs = 1000)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                lock (_lock)
                {
                    if (_isDisposed || isCompleted() || _isWaitingForInput)
                    {
                        return ExtractOutgoingTlsCore();
                    }
                }

                int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
                if (remaining <= 0)
                {
                    return ExtractOutgoingTls();
                }

                try
                {
                    _outReady.WaitOne(Math.Min(remaining, 20));
                }
                catch (ObjectDisposedException)
                {
                    return Array.Empty<byte>();
                }
            }
        }

        public void FeedIncomingTls(byte[] tlsBytes)
        {
            if (tlsBytes == null || tlsBytes.Length == 0) return;
            lock (_lock)
            {
                if (_isDisposed) return;
                _isWaitingForInput = false;
                try { _outReady.Reset(); } catch { }
                _inQueue.Enqueue(tlsBytes);
                try { _dataAvailable.Set(); } catch { }
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            if (count == 0) return 0;

            while (true)
            {
                lock (_lock)
                {
                    if (_isDisposed) return 0;
                    if (_currentInChunk != null && _currentInOffset < _currentInChunk.Length)
                    {
                        _isWaitingForInput = false;
                        int toCopy = Math.Min(count, _currentInChunk.Length - _currentInOffset);
                        Buffer.BlockCopy(_currentInChunk, _currentInOffset, buffer, offset, toCopy);
                        _currentInOffset += toCopy;
                        return toCopy;
                    }

                    if (_inQueue.Count > 0)
                    {
                        _isWaitingForInput = false;
                        _currentInChunk = _inQueue.Dequeue();
                        _currentInOffset = 0;
                        continue;
                    }

                    _isWaitingForInput = true;
                    try { _outReady.Set(); } catch { }
                }

                bool signaled;
                try
                {
                    signaled = _dataAvailable.WaitOne(15000);
                }
                catch (ObjectDisposedException)
                {
                    return 0;
                }

                if (_isDisposed) return 0;

                if (!signaled)
                {
                    throw new TimeoutException("EAP ストリーム内での TLS レコード待機がタイムアウトしました。");
                }
            }
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (_lock)
                {
                    _isDisposed = true;
                    try { _dataAvailable.Set(); } catch { }
                    try { _outReady.Set(); } catch { }
                }
                _outBuffer.Dispose();
                _dataAvailable.Dispose();
                _outReady.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
