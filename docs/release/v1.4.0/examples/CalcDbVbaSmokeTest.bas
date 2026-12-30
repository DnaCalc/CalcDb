Attribute VB_Name = "CalcDbVbaSmokeTest"
Option Explicit

' =============================================================================
' CalcDb v1.4.0 - Self-Contained Excel VBA Smoke Test (8 Checks)
'
' Reference required (Alt+F11 -> Tools -> References...):
'   [x] CalcDb 1.4 DAO Object Library   (Library name: CalcDbDAO)
'
' Run macro: RunCalcDbSmokeTest
' Output is written to the Immediate Window (Ctrl+G) and summarized in a MsgBox.
' =============================================================================

Private mPassed As Long
Private mFailed As Long
Private mSkipped As Long
Private mReport As String

Private Function TempFilePath(ByVal fileName As String) As String
    Dim baseDir As String
    baseDir = Environ$("TEMP")
    If Len(baseDir) = 0 Then baseDir = Environ$("TMP")
    If Right$(baseDir, 1) <> "\" Then baseDir = baseDir & "\"
    TempFilePath = baseDir & fileName
End Function

Private Sub SafeDeleteFile(ByVal filePath As String)
    On Error Resume Next
    If Len(Dir$(filePath)) > 0 Then Kill filePath
    On Error GoTo 0
End Sub

Private Sub LogResult(ByVal checkNo As Long, ByVal name As String, ByVal status As String, ByVal detail As String)
    Dim line As String
    line = "[" & status & "] #" & checkNo & " " & name & " - " & detail
    Debug.Print line
    mReport = mReport & line & vbCrLf
    Select Case status
        Case "PASS": mPassed = mPassed + 1
        Case "FAIL": mFailed = mFailed + 1
        Case "SKIP": mSkipped = mSkipped + 1
    End Select
End Sub

Public Sub RunCalcDbSmokeTest()
    Dim eng As CalcDbDAO.DBEngine
    Dim ws As CalcDbDAO.Workspace
    Dim db As CalcDbDAO.Database
    Dim rs As CalcDbDAO.Recordset
    Dim qdf As CalcDbDAO.QueryDef
    Dim aceEng As Object
    Dim aceDb As Object
    Dim aceRs As Object
    Dim dbPath As String
    Dim compactPath As String
    Dim expectedCount As Long
    Dim expectedSum As Double
    Dim ok As Boolean

    mPassed = 0
    mFailed = 0
    mSkipped = 0
    mReport = ""

    dbPath = TempFilePath("CalcDb_SmokeTest.accdb")
    compactPath = TempFilePath("CalcDb_SmokeTest_Compact.accdb")
    SafeDeleteFile dbPath
    SafeDeleteFile compactPath

    Debug.Print "=== CalcDb v1.4.0 VBA Smoke Test ==="

    On Error GoTo UnexpectedError

    ' Check 1: CalcDbDAO.DBEngine creation & Version
    Set eng = New CalcDbDAO.DBEngine
    Set ws = eng.Workspaces(0)
    If Len(eng.Version) > 0 And eng.Version = "16.0" Then
        LogResult 1, "DBEngine creation & Version", "PASS", "Version=" & eng.Version
    Else
        LogResult 1, "DBEngine creation & Version", "FAIL", "Unexpected Version='" & eng.Version & "'"
    End If

    ' Check 2: CreateDatabase + DDL + PrimaryKey + Secondary Index
    Set db = ws.CreateDatabase(dbPath, CalcDbDAO.dbLangGeneral, CalcDbDAO.dbVersion120)
    db.Execute _
        "CREATE TABLE Items (" & _
        "  Id LONG CONSTRAINT PrimaryKey PRIMARY KEY," & _
        "  Category TEXT(40)," & _
        "  Price DOUBLE" & _
        ")", CalcDbDAO.dbFailOnError
    db.Execute "CREATE INDEX IX_Category ON Items (Category)", CalcDbDAO.dbFailOnError
    LogResult 2, "CreateDatabase + DDL/PK/Index", "PASS", "Created Items table with PrimaryKey & IX_Category"

    ' Check 3: AddNew / Edit / Delete CRUD
    Set rs = db.OpenRecordset("Items", CalcDbDAO.dbOpenTable)
    rs.AddNew: rs!Id = 1: rs!Category = "Books": rs!Price = 20#: rs.Update
    rs.AddNew: rs!Id = 2: rs!Category = "Tools": rs!Price = 50#: rs.Update
    rs.AddNew: rs!Id = 3: rs!Category = "Books": rs!Price = 30#: rs.Update
    rs.AddNew: rs!Id = 4: rs!Category = "Temp":  rs!Price = 99#: rs.Update

    rs.Index = "PrimaryKey"
    rs.Seek "=", 2
    ok = Not rs.NoMatch
    If ok Then
        rs.Edit
        rs!Price = 55.5
        rs.Update
    End If

    rs.Seek "=", 4
    If Not rs.NoMatch Then
        rs.Delete
    Else
        ok = False
    End If

    If ok Then
        LogResult 3, "AddNew / Edit / Delete CRUD", "PASS", "Inserted 4, edited Id=2 to 55.5, deleted Id=4"
    Else
        LogResult 3, "AddNew / Edit / Delete CRUD", "FAIL", "Could not locate row during Edit/Delete"
    End If

    ' Check 4: Seek on PrimaryKey and secondary index IX_Category
    rs.Index = "PrimaryKey"
    rs.Seek "=", 2
    ok = (Not rs.NoMatch) And (Abs(CDbl(rs!Price) - 55.5) < 0.0001)

    rs.Index = "IX_Category"
    rs.Seek "=", "Books"
    ok = ok And (Not rs.NoMatch) And (CStr(rs!Category) = "Books")

    rs.Close
    Set rs = Nothing

    If ok Then
        LogResult 4, "Seek (PrimaryKey & IX_Category)", "PASS", "Matched Id=2 (55.5) and Category='Books'"
    Else
        LogResult 4, "Seek (PrimaryKey & IX_Category)", "FAIL", "Index Seek mismatch"
    End If

    ' Check 5: Parameterized QueryDef + SQL COUNT/SUM
    Set qdf = db.CreateQueryDef("qryCategoryTotals", _
        "PARAMETERS [pCat] TEXT(40); " & _
        "SELECT COUNT(*) AS Cnt, SUM(Price) AS TotalPrice FROM Items WHERE Category = [pCat]")
    qdf.Parameters("pCat").Value = "Books"
    Set rs = qdf.OpenRecordset(CalcDbDAO.dbOpenSnapshot)
    ok = (Not rs.EOF) And (CLng(rs!Cnt) = 2) And (Abs(CDbl(rs!TotalPrice) - 50#) < 0.0001)
    rs.Close
    Set rs = Nothing
    qdf.Close
    Set qdf = Nothing

    If ok Then
        LogResult 5, "Parameterized QueryDef + SUM/COUNT", "PASS", "Books: Cnt=2, TotalPrice=50.00"
    Else
        LogResult 5, "Parameterized QueryDef + SUM/COUNT", "FAIL", "Unexpected QueryDef aggregate result"
    End If

    ' Check 6: BeginTrans / Rollback atomicity + CommitTrans
    ws.BeginTrans
    db.Execute "INSERT INTO Items (Id, Category, Price) VALUES (99, 'Ghost', 999.0)", CalcDbDAO.dbFailOnError
    ws.Rollback

    ws.BeginTrans
    db.Execute "INSERT INTO Items (Id, Category, Price) VALUES (5, 'Tools', 14.5)", CalcDbDAO.dbFailOnError
    ws.CommitTrans

    expectedCount = 4
    expectedSum = 20# + 55.5 + 30# + 14.5 ' = 120.0

    Set rs = db.OpenRecordset("SELECT COUNT(*) AS Cnt, SUM(Price) AS TotalPrice FROM Items", CalcDbDAO.dbOpenSnapshot)
    ok = (Not rs.EOF) And (CLng(rs!Cnt) = expectedCount) And (Abs(CDbl(rs!TotalPrice) - expectedSum) < 0.0001)
    rs.Close
    Set rs = Nothing

    If ok Then
        LogResult 6, "BeginTrans / Rollback / CommitTrans", "PASS", "Rolled back Id=99, committed Id=5 (Cnt=4, Sum=120.00)"
    Else
        LogResult 6, "BeginTrans / Rollback / CommitTrans", "FAIL", "Post-transaction totals did not match expected Cnt=4, Sum=120.00"
    End If

    ' Check 7: CompactDatabase & reopen verification
    db.Close
    Set db = Nothing

    eng.CompactDatabase dbPath, compactPath

    Set db = ws.OpenDatabase(compactPath, False, True)
    Set rs = db.OpenRecordset("SELECT COUNT(*) AS Cnt, SUM(Price) AS TotalPrice FROM Items", CalcDbDAO.dbOpenSnapshot)
    ok = (Not rs.EOF) And (CLng(rs!Cnt) = expectedCount) And (Abs(CDbl(rs!TotalPrice) - expectedSum) < 0.0001)
    rs.Close
    Set rs = Nothing
    db.Close
    Set db = Nothing

    If ok Then
        LogResult 7, "CompactDatabase & reopen", "PASS", "Compacted .accdb verified (Cnt=4, Sum=120.00)"
    Else
        LogResult 7, "CompactDatabase & reopen", "FAIL", "Compacted .accdb totals mismatch"
    End If

    ' Check 8: Optional ACE cross-read check (skips gracefully if ACE is not installed)
    On Error Resume Next
    Set aceEng = CreateObject("DAO.DBEngine.120")
    On Error GoTo UnexpectedError

    If aceEng Is Nothing Then
        LogResult 8, "Optional ACE cross-read", "SKIP", "ACE (DAO.DBEngine.120) not installed"
    Else
        Set aceDb = aceEng.OpenDatabase(compactPath, False, True)
        Set aceRs = aceDb.OpenRecordset("SELECT COUNT(*) AS Cnt, SUM(Price) AS TotalPrice FROM Items", 4) ' 4 = dbOpenSnapshot
        ok = (Not aceRs.EOF) And (CLng(aceRs.Fields("Cnt").Value) = expectedCount) And (Abs(CDbl(aceRs.Fields("TotalPrice").Value) - expectedSum) < 0.0001)
        aceRs.Close
        aceDb.Close
        Set aceRs = Nothing
        Set aceDb = Nothing
        If ok Then
            LogResult 8, "Optional ACE cross-read", "PASS", "ACE opened CalcDb compacted .accdb cleanly (Cnt=4, Sum=120.00)"
        Else
            LogResult 8, "Optional ACE cross-read", "FAIL", "ACE read mismatched CalcDb totals"
        End If
    End If

    GoTo Teardown

UnexpectedError:
    LogResult 0, "Unexpected runtime error", "FAIL", "Err " & Err.Number & " (" & Err.Source & "): " & Err.Description

Teardown:
    On Error Resume Next
    If Not aceRs Is Nothing Then aceRs.Close
    If Not aceDb Is Nothing Then aceDb.Close
    If Not rs Is Nothing Then rs.Close
    If Not qdf Is Nothing Then qdf.Close
    If Not db Is Nothing Then db.Close
    Set aceRs = Nothing
    Set aceDb = Nothing
    Set aceEng = Nothing
    Set rs = Nothing
    Set qdf = Nothing
    Set db = Nothing
    Set ws = Nothing
    Set eng = Nothing
    SafeDeleteFile dbPath
    SafeDeleteFile compactPath
    On Error GoTo 0

    Dim summary As String
    summary = "Passed: " & mPassed & "  |  Failed: " & mFailed & "  |  Skipped: " & mSkipped
    Debug.Print "=== " & summary & " ==="

    MsgBox mReport & vbCrLf & summary, _
           IIf(mFailed = 0, vbInformation, vbCritical), _
           "CalcDb v1.4.0 VBA Smoke Test"
End Sub
