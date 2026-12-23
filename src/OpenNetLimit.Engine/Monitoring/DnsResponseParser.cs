using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace OpenNetLimit.Engine.Monitoring;

public static class DnsResponseParser
{
    /// <summary>
    /// The most records one response gives. Each address record also brought in every alias that
    /// led to it, so one 64 KB response of many CNAMEs pointing at many addresses came to millions
    /// of records, each one a write to the domain cache on the packet loop.
    /// </summary>
    internal const int MaxRecords = 64;

    /// <summary>The most aliases kept for one address, besides the name its address record has.</summary>
    internal const int MaxAliasesPerAddress = DnsDomainCache.MaxNamesPerAddress - 1;

    /// <summary>
    /// The address records in <paramref name="payload"/>, each one's aliases (CNAMEs that led to
    /// it, marked <see cref="DnsRecord.IsAlias"/>) just before it. The record that owns the
    /// address comes last, so a cache written in order keeps that name for it.
    /// </summary>
    public static List<DnsRecord> ParseResponse(ReadOnlySpan<byte> payload)
    {
        var records = new List<DnsRecord>();

        if (payload.Length < 12)
            return records;

        var flags = BinaryPrimitives.ReadUInt16BigEndian(payload[2..]);
        bool isResponse = (flags & 0x8000) != 0;
        if (!isResponse)
            return records;

        var qdCount = BinaryPrimitives.ReadUInt16BigEndian(payload[4..]);
        var anCount = BinaryPrimitives.ReadUInt16BigEndian(payload[6..]);

        if (anCount == 0)
            return records;

        int offset = 12;

        // Skip question section
        for (int i = 0; i < qdCount && offset < payload.Length; i++)
        {
            offset = SkipName(payload, offset);
            if (offset < 0 || offset + 4 > payload.Length) return records;
            offset += 4; // QTYPE + QCLASS
        }

        // Parse answer section. Track CNAME aliases so A/AAAA records are mapped to both the
        // canonical name and the originally queried alias(es) (e.g. www.youtube.com -> CDN).
        Dictionary<string, List<string>>? cnameAliases = null;
        var addressRecords = new List<DnsRecord>();
        int aliasCount = 0;

        for (int i = 0; i < anCount && offset < payload.Length
            && addressRecords.Count < MaxRecords; i++)
        {
            var nameResult = ReadName(payload, offset);
            if (nameResult is null) break;
            var (name, newOffset) = nameResult.Value;
            offset = newOffset;

            if (offset + 10 > payload.Length) break;

            var type = BinaryPrimitives.ReadUInt16BigEndian(payload[offset..]);
            offset += 2;
            offset += 2; // CLASS
            var ttl = BinaryPrimitives.ReadUInt32BigEndian(payload[offset..]);
            offset += 4;
            var rdLength = BinaryPrimitives.ReadUInt16BigEndian(payload[offset..]);
            offset += 2;

            if (offset + rdLength > payload.Length) break;

            if (type == 1 && rdLength == 4) // A record
            {
                var ip = new IPAddress(payload.Slice(offset, 4));
                addressRecords.Add(new DnsRecord(name, ip, TimeSpan.FromSeconds(Math.Max(ttl, 60))));
            }
            else if (type == 28 && rdLength == 16) // AAAA record
            {
                var ip = new IPAddress(payload.Slice(offset, 16));
                addressRecords.Add(new DnsRecord(name, ip, TimeSpan.FromSeconds(Math.Max(ttl, 60))));
            }
            else if (type == 5 && rdLength > 0 && aliasCount < MaxRecords) // CNAME record
            {
                var targetResult = ReadName(payload, offset);
                if (targetResult is { } target && !string.IsNullOrEmpty(target.name) && !string.IsNullOrEmpty(name))
                {
                    cnameAliases ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    if (!cnameAliases.TryGetValue(target.name, out var aliases))
                        cnameAliases[target.name] = aliases = [];
                    aliases.Add(name);
                    aliasCount++;
                }
            }

            offset += rdLength;
        }

        foreach (var record in addressRecords)
        {
            // Room for this record and its aliases, or nothing more fits.
            int room = MaxRecords - records.Count - 1;
            if (room < 0)
                break;
            if (cnameAliases is not null && room > 0)
            {
                // Walk back through the CNAMEs that led here (bounded, so a loop ends) and put
                // each alias before the address record, nearest first.
                int limit = Math.Min(room, MaxAliasesPerAddress);
                int added = 0;
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { record.Domain };
                var queue = new Queue<string>();
                queue.Enqueue(record.Domain);
                int steps = 0;
                while (queue.Count > 0 && steps++ < 16 && added < limit)
                {
                    var current = queue.Dequeue();
                    if (!cnameAliases.TryGetValue(current, out var aliases))
                        continue;
                    foreach (var alias in aliases)
                    {
                        if (added >= limit)
                            break;
                        if (visited.Add(alias))
                        {
                            records.Add(new DnsRecord(alias, record.Address, record.Ttl, IsAlias: true));
                            queue.Enqueue(alias);
                            added++;
                        }
                    }
                }
            }
            records.Add(record);
        }

        return records;
    }

    /// <summary>The longest name DNS allows, in the dotted form <see cref="ReadName"/> gives.</summary>
    private const int MaxNameLength = 255;

    /// <summary>
    /// The id of a DNS message, query or answer, whether it's an answer, and the name it asks
    /// about. False when it doesn't ask about exactly one name, which every lookup Windows sends
    /// does.
    /// </summary>
    internal static bool TryReadQuestion(ReadOnlySpan<byte> message, out ushort id, out bool isResponse, out string name)
    {
        id = 0;
        isResponse = false;
        name = string.Empty;
        if (message.Length < 12)
            return false;
        id = BinaryPrimitives.ReadUInt16BigEndian(message);
        isResponse = (message[2] & 0x80) != 0;
        if (BinaryPrimitives.ReadUInt16BigEndian(message[4..]) != 1)
            return false;
        if (ReadName(message, 12) is not { } question || question.name.Length == 0)
            return false;
        name = question.name;
        return true;
    }

    /// <summary>
    /// The records of <see cref="ParseResponse"/> that answer <paramref name="question"/>: an
    /// address record for that name, or one its aliases lead to from it. Any other record in the
    /// answer is about a name nobody asked for, and is left out with its aliases.
    /// </summary>
    internal static List<DnsRecord> Answering(List<DnsRecord> records, string question)
    {
        // ParseResponse gives each address record after the aliases that lead to it, so each
        // run of aliases and the record that ends it stands or falls together.
        var kept = new List<DnsRecord>(records.Count);
        int start = 0;
        for (int i = 0; i < records.Count; i++)
        {
            if (records[i].IsAlias)
                continue;
            bool asked = false;
            for (int j = start; j <= i && !asked; j++)
                asked = records[j].Domain.Equals(question, StringComparison.OrdinalIgnoreCase);
            if (asked)
            {
                for (int j = start; j <= i; j++)
                    kept.Add(records[j]);
            }
            start = i + 1;
        }
        return kept;
    }

    private static int SkipName(ReadOnlySpan<byte> data, int offset)
    {
        while (offset < data.Length)
        {
            var len = data[offset];
            if (len == 0) return offset + 1;
            if ((len & 0xC0) == 0xC0) return offset + 2; // Pointer
            offset += len + 1;
        }
        return -1;
    }

    /// <summary>
    /// A name in dotted form, or null when it's cut off or longer than DNS allows. Pointers let a
    /// few bytes stand for a name as long as the whole message, once for every record.
    /// </summary>
    private static (string name, int newOffset)? ReadName(ReadOnlySpan<byte> data, int offset)
    {
        var sb = new StringBuilder(64);
        int maxJumps = 20;
        int jumps = 0;
        int savedOffset = -1;
        bool first = true;

        while (offset < data.Length && jumps < maxJumps)
        {
            var len = data[offset];
            if (len == 0)
            {
                offset++;
                break;
            }

            if ((len & 0xC0) == 0xC0)
            {
                if (offset + 1 >= data.Length) return null;
                if (savedOffset < 0) savedOffset = offset + 2;
                offset = ((len & 0x3F) << 8) | data[offset + 1];
                if (offset >= data.Length) return null;
                jumps++;
                continue;
            }

            offset++;
            if (offset + len > data.Length) return null;

            if (sb.Length + 1 + len > MaxNameLength) return null;
            if (!first) sb.Append('.');
            first = false;

            for (int i = 0; i < len; i++)
                sb.Append((char)data[offset + i]);

            offset += len;
        }

        var finalOffset = savedOffset >= 0 ? savedOffset : offset;
        return (sb.ToString(), finalOffset);
    }
}

/// <param name="IsAlias">
/// The name is a CNAME that led to the address, not the name the address record has.
/// </param>
public readonly record struct DnsRecord(string Domain, IPAddress Address, TimeSpan Ttl, bool IsAlias = false);
