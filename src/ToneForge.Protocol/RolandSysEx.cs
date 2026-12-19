// Bağımsız, salt veri işleyen Roland SysEx çözümleyicisi. MIDI portu açmaz.
using System;

namespace ToneForge.Protocol
{
    public sealed class IdentityReply
    {
        public byte DeviceId { get; private set; }
        public byte[] Family { get; private set; }
        public byte[] Member { get; private set; }
        public byte[] Revision { get; private set; }

        internal IdentityReply(byte deviceId, byte[] family, byte[] member, byte[] revision)
        {
            DeviceId = deviceId;
            Family = family;
            Member = member;
            Revision = revision;
        }
    }

    public sealed class DataSetFrame
    {
        public byte DeviceId { get; private set; }
        public byte[] ModelId { get; private set; }
        public byte[] Address { get; private set; }
        public byte[] Data { get; private set; }

        internal DataSetFrame(byte deviceId, byte[] modelId, byte[] address, byte[] data)
        {
            DeviceId = deviceId;
            ModelId = modelId;
            Address = address;
            Data = data;
        }
    }

    // Dört bayt model kimlikli çerçeve: kurulu uygulamada statik olarak görülen şekil.
    // Bir mesajın yapısal olarak geçerli olması, KATANA-50 tarafından kabul edildiği anlamına gelmez.
    public static class RolandSysEx
    {
        public static bool TryParseIdentityReply(byte[] message, out IdentityReply reply)
        {
            reply = null;
            if (message == null || message.Length != 15 || message[0] != 0xF0 ||
                message[1] != 0x7E || message[2] > 0x7F || message[3] != 0x06 ||
                message[4] != 0x02 || message[5] != 0x41 || message[14] != 0xF7)
                return false;

            for (int i = 2; i < 14; i++)
                if (message[i] > 0x7F) return false;

            reply = new IdentityReply(message[2], Copy(message, 6, 2),
                Copy(message, 8, 2), Copy(message, 10, 4));
            return true;
        }

        public static byte Checksum(byte[] bytes, int offset, int count)
        {
            if (bytes == null) throw new ArgumentNullException("bytes");
            if (offset < 0 || count < 0 || offset > bytes.Length - count)
                throw new ArgumentOutOfRangeException("offset");

            int sum = 0;
            for (int i = offset; i < offset + count; i++)
            {
                if (bytes[i] > 0x7F) throw new ArgumentException("SysEx data must be 7-bit", "bytes");
                sum += bytes[i];
            }
            return (byte)((128 - (sum & 0x7F)) & 0x7F);
        }

        // Sadece bayt dizisi üretir. Kanıtlanmamış adresleri donanıma göndermez.
        public static byte[] CreateRequest(byte deviceId, byte[] modelId, byte[] address,
            byte[] size)
        {
            Validate7Bit(deviceId, "deviceId");
            ValidateField(modelId, 4, "modelId");
            ValidateField(address, 4, "address");
            ValidateField(size, 4, "size");

            var result = new byte[18];
            result[0] = 0xF0;
            result[1] = 0x41;
            result[2] = deviceId;
            Buffer.BlockCopy(modelId, 0, result, 3, 4);
            result[7] = 0x11;
            Buffer.BlockCopy(address, 0, result, 8, 4);
            Buffer.BlockCopy(size, 0, result, 12, 4);
            result[16] = Checksum(result, 8, 8);
            result[17] = 0xF7;
            return result;
        }

        // Sadece yapıyı çözümler; model/adres/korelasyon doğrulaması çağırana aittir.
        public static bool TryParseDataSet(byte[] message, out DataSetFrame frame)
        {
            frame = null;
            if (message == null || message.Length < 15 || message[0] != 0xF0 ||
                message[1] != 0x41 || message[7] != 0x12 ||
                message[message.Length - 1] != 0xF7)
                return false;

            for (int i = 2; i < message.Length - 1; i++)
                if (message[i] > 0x7F) return false;

            if (Checksum(message, 8, message.Length - 10) != message[message.Length - 2])
                return false;

            frame = new DataSetFrame(message[2], Copy(message, 3, 4),
                Copy(message, 8, 4), Copy(message, 12, message.Length - 14));
            return true;
        }

        // Tek bir DT1 yanıtını tam uzunluklu RQ1 ile eşleştirir. Parçalı yanıtları kabul etmez.
        public static bool TryMatchReadResponse(byte[] request, byte[] response,
            out DataSetFrame frame)
        {
            frame = null;
            if (request == null || request.Length != 18 || request[0] != 0xF0 ||
                request[1] != 0x41 || request[7] != 0x11 || request[17] != 0xF7)
                return false;

            for (int i = 2; i < 17; i++)
                if (request[i] > 0x7F) return false;
            if (Checksum(request, 8, 8) != request[16]) return false;

            long expectedLength = 0;
            for (int i = 12; i < 16; i++)
                expectedLength = (expectedLength << 7) | request[i];
            if (expectedLength < 1 || expectedLength > 4096) return false;

            DataSetFrame candidate;
            if (!TryParseDataSet(response, out candidate) ||
                candidate.DeviceId != request[2] ||
                candidate.Data.Length != expectedLength)
                return false;

            for (int i = 0; i < 4; i++)
                if (candidate.ModelId[i] != request[3 + i] ||
                    candidate.Address[i] != request[8 + i]) return false;

            frame = candidate;
            return true;
        }

        private static void ValidateField(byte[] value, int length, string name)
        {
            if (value == null) throw new ArgumentNullException(name);
            if (value.Length != length) throw new ArgumentException("Expected four bytes", name);
            for (int i = 0; i < value.Length; i++) Validate7Bit(value[i], name);
        }

        private static void Validate7Bit(byte value, string name)
        {
            if (value > 0x7F) throw new ArgumentOutOfRangeException(name);
        }

        private static byte[] Copy(byte[] source, int offset, int count)
        {
            var result = new byte[count];
            Buffer.BlockCopy(source, offset, result, 0, count);
            return result;
        }
    }
}
