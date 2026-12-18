using System.Buffers.Binary;
using System.Security.Cryptography;

using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Sql;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Full SQL replay of <c>evidence/r-q85-ready-gate/sin-cos-tan-bit-exact-and-range-accdb</c>
/// (<c>3a5e4a1b37.a1</c>, <c>W-02/685w</c>, <c>R-EXPR-1</c>, <c>BUG-SMP-067</c>): replays every
/// <c>OpenRecordset</c> SELECT query against ACE 16's kept <c>p0</c> ACCDB image, verifying exact
/// 64-bit IEEE-754 <c>VT_R8</c> bit-vectors across all 19 inputs (including <c>-X * 0</c> IEEE <c>-0.0</c>
/// sign preservation and the 1-ULP range boundary <c>±9.223371999999999E18</c> vs <c>±9.223372E18</c>),
/// plus DAO 5 (<c>Invalid procedure call</c>) and DAO 3464 (<c>Data type mismatch</c>) error queries.
/// </summary>
public sealed class Wave142R85TrigBitExactReplayTests
{
    private const string R85RelPath =
        "evidence/r-q85-ready-gate/sin-cos-tan-bit-exact-and-range-accdb/" +
        "r-q85-ready-gate.sin-cos-tan-bit-exact-and-range-accdb.3a5e4a1b37.a1.json";

    [Fact]
    public void R85_replays_every_openrecordset_call_of_3a5e4a1b37_bit_for_bit()
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(SqlFixture.Root(), R85RelPath));
        HandleEvent readEv = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == "p0" && e.Bytes is { Length: > 0 });
        byte[] p0 = Convert.FromHexString(readEv.Bytes!);
        Assert.Equal(readEv.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(p0)));

        // Extract every recorded OpenRecordset query, its expected fields (for succeeding queries), or expected error code.
        IReadOnlyList<CaptureEvent> events = record.Capture.Events;
        var expectedFields = new Dictionary<string, (int Vt, string? Bits, string? Integer)>(StringComparer.Ordinal);
        for (int i = 0; i + 1 < events.Count; i++)
        {
            if (events[i] is InvokeEvent nameEv
                && nameEv.Member == "Name"
                && nameEv.Result?.Text is { } fieldName
                && events[i + 1] is InvokeEvent valEv
                && valEv.Member == "Value"
                && valEv.Result is { } res)
            {
                expectedFields[fieldName] = (res.Vt, res.Bits, res.Integer);
            }
        }

        using var db = new WritableSqlFixture(p0);
        int succeededQueries = 0;
        int failedQueries = 0;

        foreach (InvokeEvent openEv in events.OfType<InvokeEvent>()
            .Where(e => e.Target == "db1" && e.Member == "OpenRecordset" && e.Args is { Count: > 0 }))
        {
            string sql = openEv.Args![0].Text!;
            if (openEv.ExcepInfo is { } ex)
            {
                failedQueries++;
                uint scode = Convert.ToUInt32(ex.Scode, 16);
                int expectedErr = (int)(scode & 0xFFFFU);
                string expectedDesc = ex.Description?.Text ?? string.Empty;

                using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
                Assert.Null(bindFail);
                using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
                Assert.Null(cur);
                Assert.NotNull(openFail);
                Assert.False(openFail!.IsNotModelled, $"{sql}: expected ACE {expectedErr}, got {openFail}");
                Assert.Equal(expectedErr, openFail.Number);
                Assert.Equal(expectedDesc, openFail.Message);
            }
            else
            {
                succeededQueries++;
                using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
                Assert.True(bindFail is null, $"{sql}: bind failed: {bindFail}");
                using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
                Assert.True(openFail is null, $"{sql}: open failed: {openFail}");
                cur!.MoveFirst();
                Assert.False(cur.Eof);
                for (int c = 0; c < plan!.Columns.Count; c++)
                {
                    string colName = plan.Columns[c].Name;
                    Assert.True(expectedFields.TryGetValue(colName, out (int Vt, string? Bits, string? Integer) exp),
                        $"Missing expected field '{colName}' in record");
                    Assert.True(cur.Read(c, out NativeVariant actual, out SqlFailure? readFail), $"{sql}[{colName}]: {readFail}");
                    Assert.Equal((ushort)exp.Vt, actual.Vt);
                    if (exp.Vt == (int)VarType.R8)
                    {
                        ulong expectedBits = BinaryPrimitives.ReadUInt64LittleEndian(Convert.FromHexString(exp.Bits!));
                        ulong actualBits = BitConverter.DoubleToUInt64Bits(actual.Double);
                        Assert.True(expectedBits == actualBits,
                            $"{sql}[{colName}]: expected 0x{expectedBits:X16}, actual 0x{actualBits:X16}");
                    }
                    else if (exp.Vt == (int)VarType.I4)
                    {
                        Assert.Equal(int.Parse(exp.Integer!, System.Globalization.CultureInfo.InvariantCulture), (int)actual.Int64);
                    }
                }
            }
        }

        Assert.Equal(6, succeededQueries);
        Assert.Equal(28, failedQueries);
    }
}
