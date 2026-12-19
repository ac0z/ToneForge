// In-memory test double. It sends nothing to WinMM, USB, or a real amplifier.
using System;
using System.Collections.Generic;
using System.IO;
using ToneForge.Protocol;

namespace ToneForge.Gain
{
    public enum SimulatedRequestFault
    {
        None, Timeout, CorruptChecksum, WrongAddress, WrongModel,
        WrongDevice, WrongLength, OutOfRangeValue, Disconnect
    }

    public enum SimulatedSendFault
    {
        None, Ignore, Disconnect
    }

    public sealed class SimulatedGainTransport : IGainSysExTransport
    {
        private readonly byte deviceId;
        private readonly byte[] modelId;
        private readonly byte[] address;
        private readonly int minimum;
        private readonly int maximum;
        private readonly Queue<SimulatedRequestFault> requestFaults = new Queue<SimulatedRequestFault>();
        private readonly Queue<SimulatedSendFault> sendFaults = new Queue<SimulatedSendFault>();
        private int workingGain;

        public int RequestCount { get; private set; }
        public int SendCount { get; private set; }
        public bool IsConnected { get; private set; }
        public int WorkingGain { get { return workingGain; } }
        public int StoredPresetGain { get; private set; }

        public SimulatedGainTransport(GainParameterSpec spec, int initialGain)
        {
            if (spec == null) throw new ArgumentNullException("spec");
            if (initialGain < spec.Minimum || initialGain > spec.Maximum)
                throw new ArgumentOutOfRangeException("initialGain");
            deviceId = spec.DeviceId;
            modelId = (byte[])spec.ModelId.Clone();
            address = (byte[])spec.Address.Clone();
            minimum = spec.Minimum;
            maximum = spec.Maximum;
            workingGain = initialGain;
            StoredPresetGain = initialGain;
            IsConnected = true;
        }

        public void EnqueueRequestFault(SimulatedRequestFault fault) { requestFaults.Enqueue(fault); }
        public void EnqueueSendFault(SimulatedSendFault fault) { sendFaults.Enqueue(fault); }
        public void Disconnect() { IsConnected = false; }

        public byte[] Request(byte[] request, int timeoutMilliseconds)
        {
            RequestCount++;
            EnsureConnected();
            byte[] expected = RolandSysEx.CreateRequest(deviceId, modelId, address,
                new byte[] { 0, 0, 0, 1 });
            if (!Equal(request, expected))
                throw new InvalidDataException("Simulator received an unexpected RQ1 frame");
            SimulatedRequestFault fault = requestFaults.Count == 0 ?
                SimulatedRequestFault.None : requestFaults.Dequeue();
            if (fault == SimulatedRequestFault.Disconnect)
            {
                IsConnected = false;
                throw new IOException("Simulated MIDI disconnection");
            }
            if (fault == SimulatedRequestFault.Timeout) return null;
            byte[] replyAddress = (byte[])address.Clone();
            byte[] replyModel = (byte[])modelId.Clone();
            byte replyDevice = deviceId;
            if (fault == SimulatedRequestFault.WrongAddress)
                replyAddress[3] = (byte)(replyAddress[3] == 0x7F ? 0 : replyAddress[3] + 1);
            if (fault == SimulatedRequestFault.WrongModel)
                replyModel[3] = (byte)(replyModel[3] == 0x7F ? 0 : replyModel[3] + 1);
            if (fault == SimulatedRequestFault.WrongDevice)
                replyDevice = (byte)(replyDevice == 0x7F ? 0 : replyDevice + 1);
            int replyValue = workingGain;
            if (fault == SimulatedRequestFault.OutOfRangeValue)
            {
                if (maximum < 0x7F) replyValue = maximum + 1;
                else if (minimum > 0) replyValue = minimum - 1;
                else throw new InvalidOperationException("The full 7-bit range has no out-of-range value");
            }
            byte[] reply = GainController.CreateSingleByteDataSet(replyDevice,
                replyModel, replyAddress, (byte)replyValue);
            if (fault == SimulatedRequestFault.CorruptChecksum)
                reply[13] = (byte)((reply[13] + 1) & 0x7F);
            if (fault == SimulatedRequestFault.WrongLength)
            {
                byte[] longer = new byte[16];
                Buffer.BlockCopy(reply, 0, longer, 0, 13);
                longer[13] = 0;
                longer[14] = RolandSysEx.Checksum(longer, 8, 6);
                longer[15] = 0xF7;
                return longer;
            }
            return reply;
        }

        public void Send(byte[] message, int timeoutMilliseconds)
        {
            SendCount++;
            EnsureConnected();
            DataSetFrame frame;
            if (!RolandSysEx.TryParseDataSet(message, out frame) ||
                frame.DeviceId != deviceId || !Equal(frame.ModelId, modelId) ||
                !Equal(frame.Address, address) || frame.Data.Length != 1)
                throw new InvalidDataException("Simulator received an unexpected DT1 frame");
            int value = frame.Data[0];
            if (value < minimum || value > maximum)
                throw new InvalidDataException("Simulator received an out-of-range Gain value");
            SimulatedSendFault fault = sendFaults.Count == 0 ?
                SimulatedSendFault.None : sendFaults.Dequeue();
            if (fault == SimulatedSendFault.Disconnect)
            {
                IsConnected = false;
                throw new IOException("Simulated MIDI disconnection");
            }
            if (fault == SimulatedSendFault.Ignore) return;
            workingGain = value;
        }

        private void EnsureConnected()
        {
            if (!IsConnected) throw new IOException("Simulated MIDI device is disconnected");
        }

        private static bool Equal(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }
}
