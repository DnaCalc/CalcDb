using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 106 Track 2 COM/DAO micro-closers grounded in sealed ACE 16 evidence records:
/// <list type="bullet">
///   <item><c>r-cplx-rebuild/read-cx-attach</c> (<c>5350cdaed9.a1</c> calls 42..45): <c>ComplexChildFieldObject</c> getters and 24 built-in <c>Properties</c>.</item>
///   <item><c>r-cplx-rebuild/read-cx-mv-text</c> (<c>833023e918.a1</c> calls 42..51): <c>ComplexChildRecordsetObject</c> (<c>Updatable</c>, <c>Transactions</c>, <c>Bookmarkable</c>, <c>Name</c>, <c>Type</c>, <c>RecordCount</c>, <c>BOF</c>, <c>EOF</c>) and MV text child <c>Field3</c> getters + 24 <c>Properties</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave106ComMicroClosersTests : ComManagedTestBase
{
    private const string AttachFixture = "971cacdd54cbb1bad8f9a18b022f5e0949d442fee63430a3165e9ddef5e61485"; // r-cplx-rebuild-cx-attach.accdb
    private const string MvTextFixture = "2233efae95e2757c5009cbf3df66b9232d3440de6b5176e0ec4ed8ff730d81ba"; // r-cplx-rebuild-cx-mv-text.accdb

    private static readonly (string Name, short PropertyType)[] ExpectedChildFieldProperties =
    [
        ("Value", 0), // resolved per-field
        ("Attributes", 4),
        ("CollatingOrder", 3),
        ("Type", 3),
        ("Name", 12),
        ("OrdinalPosition", 3),
        ("Size", 4),
        ("SourceField", 12),
        ("SourceTable", 12),
        ("ValidateOnSet", 1),
        ("DataUpdatable", 1),
        ("ForeignName", 12),
        ("DefaultValue", 12),
        ("ValidationRule", 12),
        ("ValidationText", 12),
        ("Required", 1),
        ("AllowZeroLength", 1),
        ("AppendOnly", 1),
        ("Expression", 12),
        ("FieldSize", 4),
        ("OriginalValue", 4),
        ("VisibleValue", 4),
        ("Precision", 0), // resolved per-field
        ("Scale", 0), // resolved per-field
    ];

    private static void AssertDaoFailure(CallResult result, int expectedNumber, string expectedSource, string? expectedDescription = null)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.Dao, result.Failure!.Kind);
        Assert.Equal(expectedNumber, result.Failure.Number);
        Assert.Equal(expectedSource, result.Failure.Source);
        if (expectedDescription is not null)
        {
            Assert.Equal(expectedDescription, result.Failure.Description);
        }
        Assert.False(result.Failure.PublishesErrorInfo);
    }

    private static void AssertNotModelledCode(CallResult result, string code)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
        Assert.StartsWith(code + ":", result.Failure.Description);
    }

    private void AssertCommonChildFieldMetadata(
        DispatchObject field,
        string expectedName,
        short expectedType,
        int expectedSize,
        int expectedAttributes,
        short expectedOrdinal,
        string expectedSourceTable,
        string expectedComplexColName)
    {
        Assert.Equal(expectedName, TextValue(Ok(Get(field, "Name"))));
        Assert.Equal(expectedType, Int16Value(Ok(Get(field, "Type"))));
        Assert.Equal(expectedSize, Int32Value(Ok(Get(field, "Size"))));
        Assert.Equal(expectedAttributes, Int32Value(Ok(Get(field, "Attributes"))));
        Assert.Equal(expectedOrdinal, Int16Value(Ok(Get(field, "OrdinalPosition"))));
        Assert.False(BoolValue(Ok(Get(field, "Required"))));
        Assert.False(BoolValue(Ok(Get(field, "AllowZeroLength"))));
        Assert.False(BoolValue(Ok(Get(field, "DataUpdatable"))));
        Assert.Equal(expectedSourceTable, TextValue(Ok(Get(field, "SourceTable"))));
        Assert.Equal(expectedName, TextValue(Ok(Get(field, "SourceField"))));
        Assert.False(BoolValue(Ok(Get(field, "IsComplex"))));
        Assert.Equal("", TextValue(Ok(Get(field, "Expression"))));
        Assert.Equal("", TextValue(Ok(Get(field, "ValidationRule"))));
        Assert.Equal("", TextValue(Ok(Get(field, "DefaultValue"))));

        DispatchObject props = Recover<DispatchObject>(Ok(Get(field, "Properties")));
        Assert.Equal((short)24, Int16Value(Ok(Get(props, "Count"))));
        for (int i = 0; i < ExpectedChildFieldProperties.Length; i++)
        {
            DispatchObject prop = Item(props, i);
            string expectedPropName = ExpectedChildFieldProperties[i].Name;
            short expectedPropType = ExpectedChildFieldProperties[i].PropertyType == 0
                ? expectedType
                : ExpectedChildFieldProperties[i].PropertyType;
            Assert.Equal(expectedPropName, TextValue(Ok(Get(prop, "Name"))));
            Assert.Equal(expectedPropType, Int16Value(Ok(Get(prop, "Type"))));
        }

        Assert.Equal(expectedAttributes, Int32Value(Ok(Get(Item(props, "Attributes"), "Value"))));
        Assert.Equal(1033, Int32Value(Ok(Get(Item(props, "CollatingOrder"), "Value"))));
        Assert.Equal(expectedType, Int16Value(Ok(Get(Item(props, "Type"), "Value"))));
        Assert.Equal(expectedName, TextValue(Ok(Get(Item(props, "Name"), "Value"))));
        Assert.Equal(expectedOrdinal, Int16Value(Ok(Get(Item(props, "OrdinalPosition"), "Value"))));
        Assert.Equal(expectedSize, Int32Value(Ok(Get(Item(props, "Size"), "Value"))));
        Assert.Equal(expectedName, TextValue(Ok(Get(Item(props, "SourceField"), "Value"))));
        Assert.Equal(expectedSourceTable, TextValue(Ok(Get(Item(props, "SourceTable"), "Value"))));
        Assert.False(BoolValue(Ok(Get(Item(props, "ValidateOnSet"), "Value"))));
        Assert.False(BoolValue(Ok(Get(Item(props, "DataUpdatable"), "Value"))));
        AssertDaoFailure(Get(Item(props, "ForeignName"), "Value"), 3219, "DAO.Field", "Invalid operation.");
        Assert.Equal("", TextValue(Ok(Get(Item(props, "DefaultValue"), "Value"))));
        Assert.Equal("", TextValue(Ok(Get(Item(props, "ValidationRule"), "Value"))));
        Assert.Equal("", TextValue(Ok(Get(Item(props, "ValidationText"), "Value"))));
        Assert.False(BoolValue(Ok(Get(Item(props, "Required"), "Value"))));
        Assert.False(BoolValue(Ok(Get(Item(props, "AllowZeroLength"), "Value"))));
        Assert.False(BoolValue(Ok(Get(Item(props, "AppendOnly"), "Value"))));
        Assert.Equal("", TextValue(Ok(Get(Item(props, "Expression"), "Value"))));
        AssertDaoFailure(Get(Item(props, "OriginalValue"), "Value"), 3251, "DAO.Field", "Operation is not supported for this type of object.");
        AssertDaoFailure(Get(Item(props, "VisibleValue"), "Value"), 3251, "DAO.Field", "Operation is not supported for this type of object.");

        string expected3078 = $"The Microsoft Access database engine cannot find the input table or query '{expectedComplexColName}'. Make sure it exists and that its name is spelled correctly.";
        AssertDaoFailure(Get(Item(props, "Precision"), "Value"), 3078, "DAO.Field", expected3078);
        AssertDaoFailure(Get(Item(props, "Scale"), "Value"), 3078, "DAO.Field", expected3078);
    }

    [Fact]
    public void Target2_ComplexChildAttachmentFields_MetadataAnd24Properties_MatchReadCxAttach()
    {
        // evidence/r-cplx-rebuild/read-cx-attach (5350cdaed9.a1 calls 36..45):
        // All 6 Attachment child fields (FileData, FileFlags, FileName, FileTimeStamp, FileType, FileURL)
        // expose full Field3 getters and 24 built-in Properties on read-only parent dynaset.
        string path = CopyFixture(AttachFixture, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: true);

        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p2'", DbOpenDynaset)));
        DispatchObject rsFields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject attField = Item(rsFields, "Att");
        ComplexChildRecordsetObject ch = Recover<ComplexChildRecordsetObject>(Ok(Get(attField, "Value")));
        DispatchObject chFields = Recover<DispatchObject>(Ok(Get(ch, "Fields")));
        Assert.Equal((short)6, Int16Value(Ok(Get(chFields, "Count"))));

        // 43[0]: FileData (Type 11, Size 0, Attributes 2, FieldSize 20020)
        DispatchObject f0 = Item(chFields, 0);
        AssertCommonChildFieldMetadata(f0, "FileData", 11, 0, 2, 0, "T.Att", "Att");
        CallResult fileDataPropVal = Ok(Get(Item(Recover<DispatchObject>(Ok(Get(f0, "Properties"))), "Value"), "Value"));
        Assert.Equal(VarType.Array | VarType.UI1, fileDataPropVal.Value!.Pointer->Type);
        Assert.Equal(20020, SafeArrays.Shape(fileDataPropVal.Value.Pointer->Pointer)[0].Count);
        fileDataPropVal.Value.Dispose();
        Assert.Equal(20020, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(f0, "Properties"))), "FieldSize"), "Value"))));

        // 43[1]: FileFlags (Type 4, Size 4, Attributes 1, Value Null, FieldSize 3259)
        DispatchObject f1 = Item(chFields, 1);
        AssertCommonChildFieldMetadata(f1, "FileFlags", 4, 4, 1, 1, "T.Att", "Att");
        Assert.Equal(VarType.Null, Ok(Get(Item(Recover<DispatchObject>(Ok(Get(f1, "Properties"))), "Value"), "Value")).Scalar.Type);
        AssertDaoFailure(Get(Item(Recover<DispatchObject>(Ok(Get(f1, "Properties"))), "FieldSize"), "Value"), 3259, "DAO.Field", "Invalid field data type.");

        // 43[2]: FileName (Type 10, Size 255, Attributes 2, Value "att-page.txt", FieldSize 3259)
        DispatchObject f2 = Item(chFields, 2);
        AssertCommonChildFieldMetadata(f2, "FileName", 10, 255, 2, 2, "T.Att", "Att");
        Assert.Equal("att-page.txt", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(f2, "Properties"))), "Value"), "Value"))));
        AssertDaoFailure(Get(Item(Recover<DispatchObject>(Ok(Get(f2, "Properties"))), "FieldSize"), "Value"), 3259, "DAO.Field", "Invalid field data type.");

        // 43[3]: FileTimeStamp (Type 8, Size 8, Attributes 1, Value Null, FieldSize 3259)
        DispatchObject f3 = Item(chFields, 3);
        AssertCommonChildFieldMetadata(f3, "FileTimeStamp", 8, 8, 1, 3, "T.Att", "Att");
        Assert.Equal(VarType.Null, Ok(Get(Item(Recover<DispatchObject>(Ok(Get(f3, "Properties"))), "Value"), "Value")).Scalar.Type);
        AssertDaoFailure(Get(Item(Recover<DispatchObject>(Ok(Get(f3, "Properties"))), "FieldSize"), "Value"), 3259, "DAO.Field", "Invalid field data type.");

        // 43[4]: FileType (Type 10, Size 255, Attributes 2, Value "txt", FieldSize 3259)
        DispatchObject f4 = Item(chFields, 4);
        AssertCommonChildFieldMetadata(f4, "FileType", 10, 255, 2, 4, "T.Att", "Att");
        Assert.Equal("txt", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(f4, "Properties"))), "Value"), "Value"))));
        AssertDaoFailure(Get(Item(Recover<DispatchObject>(Ok(Get(f4, "Properties"))), "FieldSize"), "Value"), 3259, "DAO.Field", "Invalid field data type.");

        // 43[5]: FileURL (Type 12, Size 0, Attributes 2, Value Null, FieldSize 0)
        DispatchObject f5 = Item(chFields, 5);
        AssertCommonChildFieldMetadata(f5, "FileURL", 12, 0, 2, 5, "T.Att", "Att");
        Assert.Equal(VarType.Null, Ok(Get(Item(Recover<DispatchObject>(Ok(Get(f5, "Properties"))), "Value"), "Value")).Scalar.Type);
        Assert.Equal(0, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(f5, "Properties"))), "FieldSize"), "Value"))));

        Ok(Method(ch, "Close"));
        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));

        // Refused neighbours on a writable parent dynaset (no record for updatable child field metadata or built-in property put).
        string rwPath = CopyFixture(AttachFixture, ".accdb");
        DatabaseObject rwDb = OpenDaoPath(rwPath, readOnly: false);
        RecordsetObject rwRs = Recover<RecordsetObject>(Ok(Method(rwDb, "OpenRecordset", "T", DbOpenDynaset)));
        ComplexChildRecordsetObject rwCh = Recover<ComplexChildRecordsetObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rwRs, "Fields"))), "Att"), "Value")));
        DispatchObject rwF0 = Item(Recover<DispatchObject>(Ok(Get(rwCh, "Fields"))), 0);
        AssertNotModelledCode(Get(rwF0, "Attributes"), "NotModelled.ComplexChildFieldUpdatable");
        AssertNotModelledCode(Get(rwF0, "DataUpdatable"), "NotModelled.ComplexChildFieldUpdatable");
        AssertNotModelledCode(Get(rwF0, "ValidateOnSet"), "NotModelled.ComplexChildFieldValidateOnSet");
        AssertNotModelledCode(Put(Item(Recover<DispatchObject>(Ok(Get(rwF0, "Properties"))), "Attributes"), "Value", 0), "NotModelled.BuiltInPropertyValuePut");
        Ok(Method(rwCh, "Close"));
        Ok(Method(rwRs, "Close"));
        Ok(Method(rwDb, "Close"));
    }

    [Fact]
    public void Target3_ComplexChildMvText_RecordsetAndFieldMetadata_MatchReadCxMvText()
    {
        // evidence/r-cplx-rebuild/read-cx-mv-text (833023e918.a1 calls 36..52):
        // Child Recordset2 metadata (Name, Type, Updatable, Transactions, Bookmarkable, RecordCount, BOF, EOF)
        // and MV text child field "Value" getters + 24 Properties.
        string path = CopyFixture(MvTextFixture, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: true);

        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", DbOpenDynaset)));
        ComplexChildRecordsetObject ch = Recover<ComplexChildRecordsetObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Tags"), "Value")));

        Assert.Equal("Tags", TextValue(Ok(Get(ch, "Name"))));
        Assert.Equal((short)2, Int16Value(Ok(Get(ch, "Type"))));
        Assert.False(BoolValue(Ok(Get(ch, "Updatable"))));
        Assert.False(BoolValue(Ok(Get(ch, "Transactions"))));
        Assert.True(BoolValue(Ok(Get(ch, "Bookmarkable"))));
        Assert.Equal(1, Int32Value(Ok(Get(ch, "RecordCount"))));
        Assert.False(BoolValue(Ok(Get(ch, "BOF"))));
        Assert.False(BoolValue(Ok(Get(ch, "EOF"))));

        DispatchObject chFields = Recover<DispatchObject>(Ok(Get(ch, "Fields")));
        Assert.Equal((short)1, Int16Value(Ok(Get(chFields, "Count"))));
        DispatchObject cf = Item(chFields, 0);
        AssertCommonChildFieldMetadata(cf, "Value", 10, 255, 2, 0, "T.Tags", "Tags");
        Assert.Equal("alpha", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(cf, "Properties"))), "Value"), "Value"))));
        AssertDaoFailure(Get(Item(Recover<DispatchObject>(Ok(Get(cf, "Properties"))), "FieldSize"), "Value"), 3259, "DAO.Field", "Invalid field data type.");

        Ok(Method(ch, "Close"));
        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));

        // Writable DB snapshot parent also has !IsParentUpdatable -> Updatable=False, Transactions=False, Bookmarkable=True;
        // writable DB dynaset parent has IsParentUpdatable -> Updatable/Transactions stay refused by name.
        string rwPath = CopyFixture(MvTextFixture, ".accdb");
        DatabaseObject rwDb = OpenDaoPath(rwPath, readOnly: false);

        SelectRecordsetObject snapRs = Recover<SelectRecordsetObject>(Ok(Method(rwDb, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", DbOpenSnapshot)));
        ComplexChildRecordsetObject snapCh = Recover<ComplexChildRecordsetObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(snapRs, "Fields"))), "Tags"), "Value")));
        Assert.False(BoolValue(Ok(Get(snapCh, "Updatable"))));
        Assert.False(BoolValue(Ok(Get(snapCh, "Transactions"))));
        Assert.True(BoolValue(Ok(Get(snapCh, "Bookmarkable"))));
        Ok(Method(snapCh, "Close"));
        Ok(Method(snapRs, "Close"));

        RecordsetObject dynRs = Recover<RecordsetObject>(Ok(Method(rwDb, "OpenRecordset", "T", DbOpenDynaset)));
        ComplexChildRecordsetObject dynCh = Recover<ComplexChildRecordsetObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(dynRs, "Fields"))), "Tags"), "Value")));
        Assert.True(BoolValue(Ok(Get(dynCh, "Bookmarkable"))));
        AssertNotModelledCode(Get(dynCh, "Updatable"), "NotModelled.ComplexChildUpdatable");
        AssertNotModelledCode(Get(dynCh, "Transactions"), "NotModelled.ComplexChildTransactions");
        Ok(Method(dynCh, "Close"));
        Ok(Method(dynRs, "Close"));
        Ok(Method(rwDb, "Close"));
    }
}
