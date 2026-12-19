#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ToneForge.AppCore;

public enum SimulatedParameterReadFault
{
    Timeout,
    CorruptChecksum,
    WrongAddress,
    WrongModel,
    WrongDevice,
    WrongLength,
    InvalidDataByte,
    Disconnect
}

public sealed class BoundedParameterReadAuditSink : IParameterReadAuditSink
{
    private readonly object gate = new();
    private readonly Queue<ParameterReadAuditRecord> records = new();
    private readonly int capacity;

    public BoundedParameterReadAuditSink(int capacity = 1000)
    {
        if (capacity is < 1 or > 100000) throw new ArgumentOutOfRangeException(nameof(capacity));
        this.capacity = capacity;
    }

    public IReadOnlyList<ParameterReadAuditRecord> Records
    {
        get { lock (gate) return Array.AsReadOnly(records.ToArray()); }
    }

    public void Record(ParameterReadAuditRecord record)
    {
        if (record == null) throw new ArgumentNullException(nameof(record));
        lock (gate)
        {
            records.Enqueue(record);
            while (records.Count > capacity) records.Dequeue();
        }
    }
}

// No MIDI backend, no physical write method. Values must be supplied by a test
// or a simulation scenario; the simulator does not invent unknown DSP defaults.
public sealed class SimulatedParameterReadSessionFactory : IParameterReadSessionFactory
{
    private readonly object gate = new();
    private readonly Dictionary<string, int> values = new(StringComparer.Ordinal);
    private readonly Queue<SimulatedParameterReadFault> faults = new();
    private int opened;
    private int closed;

    public int SessionsOpened => Volatile.Read(ref opened);
    public int SessionsClosed => Volatile.Read(ref closed);

    // Keep the desktop demo and CLI sweep on the same deterministic fixture.
    // A plain constructor still requires explicit values for every test.
    public static SimulatedParameterReadSessionFactory CreateDemo()
    {
        var simulator = new SimulatedParameterReadSessionFactory();
        foreach (var parameter in UniversalParameterRegistry.Katana50.All
                     .Where(p => p.ReadAccess != ParameterReadAccess.None))
        {
            simulator.SetValue(parameter.Key, parameter.Key switch
            {
                "TemporaryGain" => 95,
                "NoiseSuppressorThreshold" => 47,
                "DelayTime" => 342,
                _ => 4
            });
        }
        return simulator;
    }

    public void SetValue(string key, int value)
    {
        UniversalParameterDescriptor parameter = UniversalParameterRegistry.Katana50.Require(key);
        if (parameter.ReadAccess == ParameterReadAccess.None)
            throw new UnauthorizedAccessException("Simülasyon yalnız doğrulanmış RQ1 alanlarını destekler.");
        // A frame construction checks the 7-bit width without transmitting.
        _ = ParameterSysExCodec.BuildSimulationDataSet(parameter, value);
        lock (gate) values[key] = value;
    }

    public void EnqueueFault(SimulatedParameterReadFault fault)
    {
        if (!Enum.IsDefined(fault)) throw new ArgumentOutOfRangeException(nameof(fault));
        lock (gate) faults.Enqueue(fault);
    }

    public ValueTask<IParameterReadSession> OpenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref opened);
        return ValueTask.FromResult<IParameterReadSession>(new Session(this));
    }

    private sealed class Session : IParameterReadSession
    {
        private readonly SimulatedParameterReadSessionFactory owner;
        private bool disposed;

        public Session(SimulatedParameterReadSessionFactory owner) => this.owner = owner;

        public Task<byte[]?> ExchangeAsync(byte[] request, int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            if (disposed) throw new ObjectDisposedException(nameof(Session));
            cancellationToken.ThrowIfCancellationRequested();
            if (timeoutMilliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));
            UniversalParameterDescriptor? selected = null;
            foreach (UniversalParameterDescriptor parameter in UniversalParameterRegistry.Katana50.All)
            {
                if (parameter.ReadAccess == ParameterReadAccess.None) continue;
                byte[] candidate = ParameterSysExCodec.BuildReadRequest(parameter,
                    ParameterReadIntent.ExplicitResearch);
                if (request.SequenceEqual(candidate)) { selected = parameter; break; }
            }
            if (selected == null) throw new InvalidDataException("Simülasyon bilinmeyen RQ1 adresini reddetti.");
            int value;
            SimulatedParameterReadFault? fault = null;
            lock (owner.gate)
            {
                if (!owner.values.TryGetValue(selected.Key, out value))
                    throw new InvalidOperationException("Simülasyon değeri tanımlı değil: " + selected.Key);
                if (owner.faults.Count > 0) fault = owner.faults.Dequeue();
            }
            if (fault == SimulatedParameterReadFault.Timeout) return Task.FromResult<byte[]?>(null);
            if (fault == SimulatedParameterReadFault.Disconnect)
                throw new IOException("Simüle edilmiş MIDI bağlantısı koptu.");
            byte[] response = ParameterSysExCodec.BuildSimulationDataSet(selected, value);
            switch (fault)
            {
                case SimulatedParameterReadFault.CorruptChecksum:
                    response[^2] ^= 1;
                    break;
                case SimulatedParameterReadFault.WrongAddress:
                    response[11] ^= 1;
                    response[^2] = ToneForge.Protocol.RolandSysEx.Checksum(response, 8,
                        response.Length - 10);
                    break;
                case SimulatedParameterReadFault.WrongModel:
                    response[6] ^= 1;
                    break;
                case SimulatedParameterReadFault.WrongDevice:
                    response[2] ^= 1;
                    break;
                case SimulatedParameterReadFault.WrongLength:
                    var longer = new byte[response.Length + 1];
                    Array.Copy(response, longer, response.Length - 2);
                    longer[^3] = 0;
                    longer[^2] = ToneForge.Protocol.RolandSysEx.Checksum(longer, 8,
                        longer.Length - 10);
                    longer[^1] = 0xF7;
                    response = longer;
                    break;
                case SimulatedParameterReadFault.InvalidDataByte:
                    response[12] = 0x80;
                    break;
            }
            return Task.FromResult<byte[]?>(response);
        }

        public ValueTask DisposeAsync()
        {
            if (!disposed)
            {
                disposed = true;
                Interlocked.Increment(ref owner.closed);
            }
            return ValueTask.CompletedTask;
        }
    }
}
