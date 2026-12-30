Attribute VB_Name = "CalcDbVbaQuickStart"
Option Explicit

' =============================================================================
' CalcDb v1.4.0 - Excel VBA Quick Start (DAO)
'
' Reference required (Alt+F11 -> Tools -> References...):
'   [x] CalcDb 1.4 DAO Object Library   (Library name: CalcDbDAO)
'
' All four macros below compile cleanly with ONLY "CalcDb 1.4 DAO Object Library"
' checked (even on a machine without Microsoft Access / ACE installed).
' Open the Immediate Window (Ctrl+G) to view output.
' =============================================================================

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

' -----------------------------------------------------------------------------
' 1. Create an .accdb, add PK & secondary index, insert rows, Seek, FindFirst,
'    test Rollback / CommitTrans, CompactDatabase, and print results.
' -----------------------------------------------------------------------------
Public Sub QuickStart_CreateAndQuery()
    Dim eng As CalcDbDAO.DBEngine
    Dim ws As CalcDbDAO.Workspace
    Dim db As CalcDbDAO.Database
    Dim rs As CalcDbDAO.Recordset
    Dim rsDyn As CalcDbDAO.Recordset
    Dim dbPath As String
    Dim compactPath As String

    dbPath = TempFilePath("CalcDb_QuickStart.accdb")
    compactPath = TempFilePath("CalcDb_QuickStart_Compact.accdb")
    SafeDeleteFile dbPath
    SafeDeleteFile compactPath

    On Error GoTo Cleanup

    Set eng = New CalcDbDAO.DBEngine
    Set ws = eng.Workspaces(0)
    Set db = ws.CreateDatabase(dbPath, CalcDbDAO.dbLangGeneral, CalcDbDAO.dbVersion120)

    db.Execute _
        "CREATE TABLE Products (" & _
        "  Id LONG CONSTRAINT PrimaryKey PRIMARY KEY," & _
        "  Category TEXT(40)," & _
        "  Name TEXT(80)," & _
        "  Price DOUBLE" & _
        ")", CalcDbDAO.dbFailOnError
    db.Execute "CREATE INDEX IX_Category ON Products (Category)", CalcDbDAO.dbFailOnError

    ' Insert via DAO AddNew / Update
    Set rs = db.OpenRecordset("Products", CalcDbDAO.dbOpenTable)
    rs.AddNew
    rs!Id = 1
    rs!Category = "Hardware"
    rs!Name = "USB-C Dock"
    rs!Price = 89.5
    rs.Update

    rs.AddNew
    rs!Id = 2
    rs!Category = "Books"
    rs!Name = "Access SQL Handbook"
    rs!Price = 39#
    rs.Update

    ' Insert via SQL
    db.Execute "INSERT INTO Products (Id, Category, Name, Price) VALUES (3, 'Hardware', 'Mechanical Keyboard', 129.99)", CalcDbDAO.dbFailOnError

    ' Indexed Seek on PrimaryKey and secondary index IX_Category
    rs.Index = "PrimaryKey"
    rs.Seek "=", 2
    If Not rs.NoMatch Then
        Debug.Print "Seek PrimaryKey=2   :", rs!Name, rs!Price
    End If

    rs.Index = "IX_Category"
    rs.Seek "=", "Hardware"
    If Not rs.NoMatch Then
        Debug.Print "Seek IX_Category    :", rs!Id, rs!Name
    End If
    rs.Close
    Set rs = Nothing

    ' FindFirst on a dynaset
    Set rsDyn = db.OpenRecordset("SELECT Id, Category, Name, Price FROM Products ORDER BY Id", CalcDbDAO.dbOpenDynaset)
    rsDyn.FindFirst "Price > 100"
    If Not rsDyn.NoMatch Then
        Debug.Print "FindFirst Price>100 :", rsDyn!Name, rsDyn!Price
    End If
    rsDyn.Close
    Set rsDyn = Nothing

    ' Transaction Rollback + CommitTrans
    ws.BeginTrans
    db.Execute "INSERT INTO Products (Id, Category, Name, Price) VALUES (99, 'Temp', 'Rolled Back', 1.0)", CalcDbDAO.dbFailOnError
    ws.Rollback

    ws.BeginTrans
    db.Execute "INSERT INTO Products (Id, Category, Name, Price) VALUES (4, 'Books', 'VBA Patterns', 45.0)", CalcDbDAO.dbFailOnError
    ws.CommitTrans

    db.Close
    Set db = Nothing

    ' CompactDatabase and reopen read-only
    eng.CompactDatabase dbPath, compactPath

    Set db = ws.OpenDatabase(compactPath, False, True)
    Set rs = db.OpenRecordset("SELECT Id, Category, Name, Price FROM Products ORDER BY Id", CalcDbDAO.dbOpenSnapshot)
    Debug.Print "--- Compacted Products ---"
    Do While Not rs.EOF
        Debug.Print rs!Id, rs!Category, rs!Name, Format$(rs!Price, "0.00")
        rs.MoveNext
    Loop
    Debug.Print "QuickStart_CreateAndQuery: OK"

Cleanup:
    Dim errNum As Long
    Dim errDesc As String
    errNum = Err.Number
    errDesc = Err.Description
    On Error Resume Next
    If Not rsDyn Is Nothing Then rsDyn.Close
    If Not rs Is Nothing Then rs.Close
    If Not db Is Nothing Then db.Close
    Set rsDyn = Nothing
    Set rs = Nothing
    Set db = Nothing
    Set ws = Nothing
    Set eng = Nothing
    SafeDeleteFile dbPath
    SafeDeleteFile compactPath
    On Error GoTo 0
    If errNum <> 0 Then Err.Raise errNum, "QuickStart_CreateAndQuery", errDesc
End Sub

' -----------------------------------------------------------------------------
' 2. Query a CalcDb .accdb and copy results onto the active Excel worksheet
'    via Range.CopyFromRecordset (with column headers).
' -----------------------------------------------------------------------------
Public Sub QuickStart_CopyToWorksheet()
    Dim eng As CalcDbDAO.DBEngine
    Dim db As CalcDbDAO.Database
    Dim rs As CalcDbDAO.Recordset
    Dim wsSheet As Worksheet
    Dim dbPath As String
    Dim i As Long

    dbPath = TempFilePath("CalcDb_CopySheet.accdb")
    SafeDeleteFile dbPath

    On Error GoTo Cleanup

    Set eng = New CalcDbDAO.DBEngine
    Set db = eng.CreateDatabase(dbPath, CalcDbDAO.dbLangGeneral, CalcDbDAO.dbVersion120)
    db.Execute "CREATE TABLE Sales (Region TEXT(20), Quarter TEXT(4), Revenue DOUBLE)", CalcDbDAO.dbFailOnError
    db.Execute "INSERT INTO Sales VALUES ('North', 'Q1', 125000.5)", CalcDbDAO.dbFailOnError
    db.Execute "INSERT INTO Sales VALUES ('South', 'Q1', 98400.0)", CalcDbDAO.dbFailOnError
    db.Execute "INSERT INTO Sales VALUES ('West',  'Q1', 141250.75)", CalcDbDAO.dbFailOnError

    Set rs = db.OpenRecordset("SELECT Region, Quarter, Revenue FROM Sales ORDER BY Region", CalcDbDAO.dbOpenSnapshot)

    Set wsSheet = ActiveSheet
    wsSheet.Cells.ClearContents
    For i = 0 To rs.Fields.Count - 1
        wsSheet.Cells(1, i + 1).Value = rs.Fields(i).Name
    Next i
    wsSheet.Range("A2").CopyFromRecordset rs
    wsSheet.Columns("A:C").AutoFit

    Debug.Print "QuickStart_CopyToWorksheet: Copied rows to " & wsSheet.Name

Cleanup:
    Dim errNum As Long
    Dim errDesc As String
    errNum = Err.Number
    errDesc = Err.Description
    On Error Resume Next
    If Not rs Is Nothing Then rs.Close
    If Not db Is Nothing Then db.Close
    Set rs = Nothing
    Set db = Nothing
    Set eng = Nothing
    SafeDeleteFile dbPath
    On Error GoTo 0
    If errNum <> 0 Then Err.Raise errNum, "QuickStart_CopyToWorksheet", errDesc
End Sub

' -----------------------------------------------------------------------------
' 3. Late-bound usage: works with ZERO VBA References checked (when copied into
'    a standalone module without the early-bound CalcDbDAO procedures above).
' -----------------------------------------------------------------------------
Public Sub QuickStart_LateBound()
    Const dbLangGeneral As String = ";LANGID=0x0409;CP=1252;COUNTRY=0"
    Const dbVersion120 As Long = 128
    Const dbOpenSnapshot As Long = 4
    Const dbFailOnError As Long = 128

    Dim eng As Object
    Dim db As Object
    Dim rs As Object
    Dim dbPath As String

    dbPath = TempFilePath("CalcDb_LateBound.accdb")
    SafeDeleteFile dbPath

    On Error GoTo Cleanup

    Set eng = CreateObject("CalcDb.DBEngine")
    Set db = eng.CreateDatabase(dbPath, dbLangGeneral, dbVersion120)
    db.Execute "CREATE TABLE Notes (Id LONG PRIMARY KEY, Body TEXT(100))", dbFailOnError
    db.Execute "INSERT INTO Notes VALUES (1, 'Created via CreateObject(""CalcDb.DBEngine"")')", dbFailOnError

    Set rs = db.OpenRecordset("SELECT Id, Body FROM Notes", dbOpenSnapshot)
    Do While Not rs.EOF
        Debug.Print "LateBound:", rs.Fields("Id").Value, rs.Fields("Body").Value
        rs.MoveNext
    Loop

Cleanup:
    Dim errNum As Long
    Dim errDesc As String
    errNum = Err.Number
    errDesc = Err.Description
    On Error Resume Next
    If Not rs Is Nothing Then rs.Close
    If Not db Is Nothing Then db.Close
    Set rs = Nothing
    Set db = Nothing
    Set eng = Nothing
    SafeDeleteFile dbPath
    On Error GoTo 0
    If errNum <> 0 Then Err.Raise errNum, "QuickStart_LateBound", errDesc
End Sub

' -----------------------------------------------------------------------------
' 4. Parallel side-by-side execution: CalcDbDAO and Microsoft ACE in one macro.
'
' Tip: If you also check "Microsoft Office 16.0 Access database engine Object
' Library" (DAO) in Tools -> References..., you can early-bind ACE directly:
'     Dim aceEng As New DAO.DBEngine
'     Dim aceDb As DAO.Database
'     Dim aceRs As DAO.Recordset
' Below we use CreateObject("DAO.DBEngine.120") so this module still compiles
' cleanly on machines without ACE installed.
' -----------------------------------------------------------------------------
Public Sub QuickStart_SideBySideWithAce()
    Const dbOpenSnapshot As Long = 4

    Dim calcEng As CalcDbDAO.DBEngine
    Dim calcDb As CalcDbDAO.Database
    Dim calcRs As CalcDbDAO.Recordset
    Dim aceEng As Object
    Dim aceDb As Object
    Dim aceRs As Object
    Dim dbPath As String

    dbPath = TempFilePath("CalcDb_SideBySide.accdb")
    SafeDeleteFile dbPath

    On Error GoTo Cleanup

    ' Write with CalcDb
    Set calcEng = New CalcDbDAO.DBEngine
    Set calcDb = calcEng.CreateDatabase(dbPath, CalcDbDAO.dbLangGeneral, CalcDbDAO.dbVersion120)
    calcDb.Execute "CREATE TABLE Metrics (Id LONG PRIMARY KEY, Label TEXT(30), Amount DOUBLE)", CalcDbDAO.dbFailOnError
    calcDb.Execute "INSERT INTO Metrics VALUES (1, 'Alpha', 10.5)", CalcDbDAO.dbFailOnError
    calcDb.Execute "INSERT INTO Metrics VALUES (2, 'Beta',  24.5)", CalcDbDAO.dbFailOnError
    calcDb.Close
    Set calcDb = Nothing

    ' Read with CalcDb
    Set calcDb = calcEng.OpenDatabase(dbPath, False, True)
    Set calcRs = calcDb.OpenRecordset("SELECT COUNT(*) AS Cnt, SUM(Amount) AS Total FROM Metrics", CalcDbDAO.dbOpenSnapshot)
    Debug.Print "CalcDb read -> Cnt=" & calcRs!Cnt & ", Total=" & calcRs!Total
    calcRs.Close
    calcDb.Close
    Set calcRs = Nothing
    Set calcDb = Nothing

    ' Read the same .accdb with Microsoft ACE (if installed)
    On Error Resume Next
    Set aceEng = CreateObject("DAO.DBEngine.120")
    On Error GoTo Cleanup

    If aceEng Is Nothing Then
        Debug.Print "ACE read    -> SKIPPED (Microsoft ACE / DAO.DBEngine.120 not installed on this machine)"
    Else
        Set aceDb = aceEng.OpenDatabase(dbPath, False, True)
        Set aceRs = aceDb.OpenRecordset("SELECT COUNT(*) AS Cnt, SUM(Amount) AS Total FROM Metrics", dbOpenSnapshot)
        Debug.Print "ACE read    -> Cnt=" & aceRs.Fields("Cnt").Value & ", Total=" & aceRs.Fields("Total").Value
        aceRs.Close
        aceDb.Close
    End If

Cleanup:
    Dim errNum As Long
    Dim errDesc As String
    errNum = Err.Number
    errDesc = Err.Description
    On Error Resume Next
    If Not aceRs Is Nothing Then aceRs.Close
    If Not aceDb Is Nothing Then aceDb.Close
    If Not calcRs Is Nothing Then calcRs.Close
    If Not calcDb Is Nothing Then calcDb.Close
    Set aceRs = Nothing
    Set aceDb = Nothing
    Set aceEng = Nothing
    Set calcRs = Nothing
    Set calcDb = Nothing
    Set calcEng = Nothing
    SafeDeleteFile dbPath
    On Error GoTo 0
    If errNum <> 0 Then Err.Raise errNum, "QuickStart_SideBySideWithAce", errDesc
End Sub
