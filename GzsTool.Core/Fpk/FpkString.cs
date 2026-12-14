using System.IO;
using System.Linq;
using System.Text;
using GzsTool.Core.Utility;

namespace GzsTool.Core.Fpk
{
    public class FpkString
    {
        public string Value { get; set; }
        public byte[] EncryptedValue { get; set; }
        public int StringOffset { get; set; }
        public int StringLength { get; set; }
        public bool ValueResolved { get; set; }

        // The same name read up to its terminating zero byte, ignoring the stored length.
        // Some archives are "locked" by storing a length that runs past the end of the name,
        // so the name read by length drags in the following names and a zero byte, and no
        // file can be created under it. The terminated name is what the game itself goes by.
        private string _terminatedValue;

        public bool ValueEncrypted
        {
            get { return EncryptedValue != null; }
        }

        public static FpkString ReadFpkString(Stream input)
        {
            FpkString fpkString = new FpkString();
            fpkString.Read(input);
            return fpkString;
        }

        private void Read(Stream input)
        {
            BinaryReader reader = new BinaryReader(input, Encoding.Latin1, true);
            StringOffset = reader.ReadInt32();
            reader.Skip(4);
            StringLength = reader.ReadInt32();
            reader.Skip(4);

            long endPosition = input.Position;
            input.Position = StringOffset;
            Value = reader.ReadString(StringLength);
            input.Position = StringOffset;
            _terminatedValue = ReadUpToTerminator(input);
            input.Position = endPosition;
        }

        private static string ReadUpToTerminator(Stream input)
        {
            StringBuilder builder = new StringBuilder();
            int next;
            // Stops at the zero byte, or at the end of the file if there is none.
            while ((next = input.ReadByte()) > 0)
            {
                // A byte maps straight onto the same Latin-1 character, matching how names are read elsewhere.
                builder.Append((char) next);
            }
            return builder.ToString();
        }

        /// <summary>
        ///     For names that come without a checksum (references): a real name never contains a
        ///     zero byte, so if the one read by its stored length does, that length was tampered
        ///     with and the name really ends at the first zero byte.
        /// </summary>
        public void RepairTamperedLength()
        {
            if (Value.IndexOf('\0') >= 0)
            {
                Value = _terminatedValue;
            }
        }

        public override string ToString()
        {
            return Value;
        }

        public void ResolveString(byte[] md5Hash)
        {
            bool resolved;
            byte[] entryNameHash = Hashing.Md5HashText(Value);

            // A locked archive: the name read by its stored length doesn't match the checksum, but
            // the name up to its zero byte does. Use that one. Repacking then writes the real length,
            // which leaves the archive unlocked.
            if (entryNameHash.SequenceEqual(md5Hash) == false
                && _terminatedValue != null
                && _terminatedValue != Value
                && Hashing.Md5HashText(_terminatedValue).SequenceEqual(md5Hash))
            {
                Value = _terminatedValue;
                entryNameHash = md5Hash;
            }

            if (entryNameHash.SequenceEqual(md5Hash) == false)
            {
                EncryptedValue = Encoding.Latin1.GetBytes(Value);
                string resolvedValue;
                resolved = Hashing.TryGetFileNameFromMd5Hash(md5Hash, Value, out resolvedValue);
                Value = resolvedValue;
            }
            else
            {
                resolved = true;
            }

            ValueResolved = resolved;
        }

        public void WriteString(Stream output)
        {
            BinaryWriter writer = new BinaryWriter(output, Encoding.Latin1, true);
            StringOffset = (int) output.Position;
            string value = ValueEncrypted ? Encoding.Latin1.GetString(EncryptedValue) : Value;
            StringLength = value.Length;
            writer.WriteNullTerminatedString(value);
        }

        public void Write(Stream output)
        {
            BinaryWriter writer = new BinaryWriter(output, Encoding.Latin1, true);
            writer.Write(StringOffset);
            writer.WriteZeros(4);
            writer.Write(StringLength);
            writer.WriteZeros(4);
        }
    }
}
