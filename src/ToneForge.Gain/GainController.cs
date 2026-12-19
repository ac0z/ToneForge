// Hardware-independent Gain transaction. The caller supplies a validated address,
// range, and temporary-write evidence; this file never opens a MIDI port.
using System;
using System.Collections.Generic;
using System.IO;
using ToneForge.Protocol;

namespace ToneForge.Gain
{
    public interface IGainSysExTransport
    {
        // Return one raw SysEx response, or null on timeout. Throw on disconnection.
        byte[] Request(byte[] request, int timeoutMilliseconds);
        // A successful return means only that the transport accepted the frame.
        void Send(byte[] message, int timeoutMilliseconds);
    }

    public sealed class GainParameterSpec
    {
        private readonly byte[] modelId;
        private readonly byte[] address;
        public byte DeviceId { get; private set; }
        public byte[] ModelId { get { return (byte[])modelId.Clone(); } }
        public byte[] Address { get { return (byte[])address.Clone(); } }
        public int Minimum { get; private set; }
        public int Maximum { get; private set; }
        public int MaximumStep { get; private set; }
        public string TemporaryWriteEvidence { get; private set; }

        public GainParameterSpec(byte deviceId, byte[] modelId, byte[] address,
            int minimum, int maximum, int maximumStep, string temporaryWriteEvidence)
        {
            if (deviceId > 0x7F) throw new ArgumentOutOfRangeException("deviceId");
            this.modelId = CopyFour(modelId, "modelId");
            this.address = CopyFour(address, "address");
            if (minimum < 0 || maximum > 0x7F || minimum >= maximum)
                throw new ArgumentOutOfRangeException("minimum", "Expected a nonempty 7-bit range");
            if (maximumStep < 1 || maximumStep > maximum - minimum)
                throw new ArgumentOutOfRangeException("maximumStep");
            DeviceId = deviceId;
            Minimum = minimum;
            Maximum = maximum;
            MaximumStep = maximumStep;
            TemporaryWriteEvidence = temporaryWriteEvidence;
        }

        private static byte[] CopyFour(byte[] value, string name)
        {
            if (value == null || value.Length != 4) throw new ArgumentException("Four bytes required", name);
            byte[] copy = (byte[])value.Clone();
            foreach (byte item in copy)
                if (item > 0x7F) throw new ArgumentOutOfRangeException(name, "Only 7-bit bytes allowed");
            return copy;
        }
    }

    public sealed class GainTrafficRecord
    {
        public string TimeUtc { get; internal set; }
        public string Operation { get; internal set; }
        public string Direction { get; internal set; }
        public string Hex { get; internal set; }
        public string Outcome { get; internal set; }
    }

    public sealed class GainChangeResult
    {
        public string Status { get; internal set; }
        public int? OriginalValue { get; internal set; }
        public int RequestedValue { get; internal set; }
        public int? ChangedReadback { get; internal set; }
        public int? RestoredReadback { get; internal set; }
        public bool OriginalRestored { get { return Status == "Restored"; } }
        public string Error { get; internal set; }
        public GainTrafficRecord[] Traffic { get; internal set; }
    }

    public sealed class GainController
    {
        private static readonly byte[] OneByte = { 0, 0, 0, 1 };
        private readonly IGainSysExTransport transport;
        private readonly GainParameterSpec spec;
        private readonly List<GainTrafficRecord> traffic = new List<GainTrafficRecord>();
        private bool writeLockedOut;

        public GainController(IGainSysExTransport transport, GainParameterSpec spec)
        {
            if (transport == null) throw new ArgumentNullException("transport");
            if (spec == null) throw new ArgumentNullException("spec");
            this.transport = transport;
            this.spec = spec;
        }

        public GainTrafficRecord[] Traffic { get { return traffic.ToArray(); } }
        public bool WriteLockedOut { get { return writeLockedOut; } }

        public int Read(int timeoutMilliseconds)
        {
            ValidateTimeout(timeoutMilliseconds);
            byte[] request = RolandSysEx.CreateRequest(spec.DeviceId, spec.ModelId,
                spec.Address, OneByte);
            Record("RQ1", "TX", request, "attempt");
            byte[] response;
            try { response = transport.Request(request, timeoutMilliseconds); }
            catch (Exception ex)
            {
                Record("RQ1", "ERROR", null, ex.GetType().Name + ": " + ex.Message);
                throw;
            }
            if (response == null)
            {
                Record("RQ1", "ERROR", null, "timeout");
                throw new TimeoutException("Gain RQ1 timed out");
            }
            Record("RQ1", "RX", response, "received");
            DataSetFrame frame;
            if (!RolandSysEx.TryMatchReadResponse(request, response, out frame))
            {
                Record("RQ1", "ERROR", null, "invalid device, model, address, length, or checksum");
                throw new InvalidDataException("Gain RQ1 response has invalid device, model, address, length, or checksum");
            }
            int value = frame.Data[0];
            if (value < spec.Minimum || value > spec.Maximum)
            {
                Record("RQ1", "ERROR", null, "value outside validated range: " + value);
                throw new InvalidDataException("Gain RQ1 value outside validated range: " + value);
            }
            return value;
        }

        public GainChangeResult ChangeAndRestore(int requestedValue, int timeoutMilliseconds)
        {
            return ChangeAndRestore(requestedValue, timeoutMilliseconds, null);
        }

        // expectedOriginal is captured in a durable journal before entering this transaction.
        public GainChangeResult ChangeAndRestore(int requestedValue, int timeoutMilliseconds,
            int? expectedOriginal)
        {
            ValidateTimeout(timeoutMilliseconds);
            var result = new GainChangeResult { RequestedValue = requestedValue };
            if (writeLockedOut)
                return Finish(result, "WriteLockedOut", "Prior write could not be safely verified; inspect device state before creating a new controller");
            // The address name or a guessed range alone does not open the write gate.
            if (String.IsNullOrWhiteSpace(spec.TemporaryWriteEvidence))
                return Finish(result, "WriteGateClosed", "Temporary-only write evidence is required");
            if (requestedValue < spec.Minimum || requestedValue > spec.Maximum)
                return Finish(result, "Rejected", "Requested Gain is outside the validated range");

            int original;
            try { original = Read(timeoutMilliseconds); }
            catch (Exception ex) { return Finish(result, "PreReadFailed", ex.Message); }
            result.OriginalValue = original;

            if (expectedOriginal.HasValue && original != expectedOriginal.Value)
                return Finish(result, "PreReadChanged", "Gain changed since the durable pre-read; no write attempted");

            if (requestedValue == original || Math.Abs(requestedValue - original) > spec.MaximumStep)
                return Finish(result, "Rejected", "Gain change must be small and nonzero");

            try { SendValue(requestedValue, timeoutMilliseconds); }
            catch (Exception ex) { return Fault(result, "ChangeSendFailed", ex.Message); }

            int changed;
            try { changed = Read(timeoutMilliseconds); }
            catch (Exception ex) { return Fault(result, "ChangeVerificationFailed", ex.Message); }
            result.ChangedReadback = changed;
            if (changed != requestedValue)
                return Fault(result, "ChangeVerificationFailed", "Readback did not match requested Gain; no further writes attempted");

            try { SendValue(original, timeoutMilliseconds); }
            catch (Exception ex) { return Fault(result, "RestoreSendFailed", ex.Message); }

            int restored;
            try { restored = Read(timeoutMilliseconds); }
            catch (Exception ex) { return Fault(result, "RestoreVerificationFailed", ex.Message); }
            result.RestoredReadback = restored;
            if (restored != original)
                return Fault(result, "RestoreVerificationFailed", "Original Gain was not confirmed; no further writes attempted");
            return Finish(result, "Restored", null);
        }

        private void SendValue(int value, int timeoutMilliseconds)
        {
            byte[] frame = CreateSingleByteDataSet(spec.DeviceId, spec.ModelId,
                spec.Address, (byte)value);
            Record("DT1", "TX", frame, "attempt");
            try
            {
                transport.Send(frame, timeoutMilliseconds);
                Record("DT1", "STATUS", null, "transport accepted; device state requires RQ1 readback");
            }
            catch (Exception ex)
            {
                Record("DT1", "ERROR", null, ex.GetType().Name + ": " + ex.Message);
                throw;
            }
        }

        public static byte[] CreateSingleByteDataSet(byte deviceId, byte[] modelId,
            byte[] address, byte value)
        {
            // Reuse RQ1 validation for 7-bit device/model/address fields.
            RolandSysEx.CreateRequest(deviceId, modelId, address, OneByte);
            if (value > 0x7F) throw new ArgumentOutOfRangeException("value");
            byte[] result = new byte[15];
            result[0] = 0xF0;
            result[1] = 0x41;
            result[2] = deviceId;
            Buffer.BlockCopy(modelId, 0, result, 3, 4);
            result[7] = 0x12;
            Buffer.BlockCopy(address, 0, result, 8, 4);
            result[12] = value;
            result[13] = RolandSysEx.Checksum(result, 8, 5);
            result[14] = 0xF7;
            return result;
        }

        private GainChangeResult Finish(GainChangeResult result, string status, string error)
        {
            result.Status = status;
            result.Error = error;
            result.Traffic = traffic.ToArray();
            return result;
        }

        private GainChangeResult Fault(GainChangeResult result, string status, string error)
        {
            // A DT1 may have reached the amplifier even if the transport reported an error.
            // Further writes require a fresh, explicitly reviewed hardware state.
            writeLockedOut = true;
            return Finish(result, status, error);
        }

        private void Record(string operation, string direction, byte[] bytes, string outcome)
        {
            traffic.Add(new GainTrafficRecord {
                TimeUtc = DateTime.UtcNow.ToString("o"), Operation = operation,
                Direction = direction,
                Hex = bytes == null ? null : BitConverter.ToString(bytes).Replace('-', ' '),
                Outcome = outcome
            });
        }

        private static void ValidateTimeout(int timeoutMilliseconds)
        {
            if (timeoutMilliseconds < 100 || timeoutMilliseconds > 10000)
                throw new ArgumentOutOfRangeException("timeoutMilliseconds");
        }
    }
}
