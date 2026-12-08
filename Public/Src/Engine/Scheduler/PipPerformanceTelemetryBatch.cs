// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Text;

namespace BuildXL.Scheduler
{
    /// <summary>
    /// Packs already-encoded records into the existing telemetry envelope.
    /// </summary>
    internal sealed class PipPerformanceTelemetryBatch
    {
        private static readonly byte[] s_prefix = Encoding.UTF8.GetBytes("{\"TopPipsPerformanceInfo\":[");
        private static readonly byte[] s_suffix = Encoding.UTF8.GetBytes("]}");
        private readonly MemoryStream m_buffer = new MemoryStream();
        private readonly int m_byteLimit;

        internal static int EnvelopeBytes => s_prefix.Length + s_suffix.Length;
        internal int Count { get; private set; }

        internal PipPerformanceTelemetryBatch(int byteLimit)
        {
            m_byteLimit = byteLimit;
            m_buffer.Write(s_prefix, 0, s_prefix.Length);
        }

        internal bool CanFitInEmptyBatch(int recordBytes) => recordBytes <= m_byteLimit - EnvelopeBytes;

        internal bool CanFit(int recordBytes) =>
            recordBytes <= m_byteLimit - m_buffer.Length - s_suffix.Length - (Count == 0 ? 0 : 1);

        internal void Add(byte[] record)
        {
            if (Count > 0)
            {
                m_buffer.WriteByte((byte)',');
            }

            m_buffer.Write(record, 0, record.Length);
            Count++;
        }

        internal string TakeMessage()
        {
            m_buffer.Write(s_suffix, 0, s_suffix.Length);
            string message = Encoding.UTF8.GetString(m_buffer.GetBuffer(), 0, checked((int)m_buffer.Length));
            m_buffer.SetLength(s_prefix.Length);
            m_buffer.Position = s_prefix.Length;
            Count = 0;
            return message;
        }
    }
}
