Attribute VB_Name = "CalcDbAdoExample"
Option Explicit

' =============================================================================
' CalcDb v1.3.0 - Excel VBA ADO Example (CalcDbADODB + Late Binding)
'
' Reference required for AdoExample_EarlyBound (Tools -> References...):
'   [x] CalcDb 1.3 ActiveX Data Objects Library   (Library name: CalcDbADODB)
'
' AdoExample_LateBound requires ZERO VBA References (when copied into a
' standalone module without the early-bound CalcDbADODB procedure below).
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

Private Sub CreateEmptyAccdb(ByVal dbPath As String)
    Const dbLangGeneral As String = ";LANGID=0x0409;CP=1252;COUNTRY=0"
    Const dbVersion120 As Long = 128
    Dim eng As Object
    Dim db As Object

    ' Uses late-bound CalcDb.DBEngine so this module compiles with only CalcDbADODB checked.
    Set eng = CreateObject("CalcDb.DBEngine")
    Set db = eng.CreateDatabase(dbPath, dbLangGeneral, dbVersion120)
    db.Close
    Set db = Nothing
    Set eng = Nothing
End Sub

' -----------------------------------------------------------------------------
' 1. Explicit CalcDbADODB: Connection, parameterized Command, and Recordset
' -----------------------------------------------------------------------------
Public Sub AdoExample_EarlyBound()
    Dim cn As CalcDbADODB.Connection
    Dim cmd As CalcDbADODB.Command
    Dim rs As CalcDbADODB.Recordset
    Dim rsSummary As CalcDbADODB.Recordset
    Dim dbPath As String

    dbPath = TempFilePath("CalcDb_AdoEarly.accdb")
    SafeDeleteFile dbPath

    On Error GoTo Cleanup

    CreateEmptyAccdb dbPath

    Set cn = New CalcDbADODB.Connection
    cn.Open "Provider=Microsoft.ACE.OLEDB.12.0;Data Source=" & dbPath & ";"

    cn.Execute "CREATE TABLE Orders (Id LONG PRIMARY KEY, Customer TEXT(60), Amount DOUBLE)"
    cn.Execute "INSERT INTO Orders (Id, Customer, Amount) VALUES (1, 'Contoso', 120.5)"
    cn.Execute "INSERT INTO Orders (Id, Customer, Amount) VALUES (2, 'Fabrikam', 75.0)"
    cn.Execute "INSERT INTO Orders (Id, Customer, Amount) VALUES (3, 'Contoso', 204.5)"

    ' Parameterized Command query
    Set cmd = New CalcDbADODB.Command
    Set cmd.ActiveConnection = cn
    cmd.CommandType = CalcDbADODB.adCmdText
    cmd.CommandText = "SELECT Id, Customer, Amount FROM Orders WHERE Customer = ? ORDER BY Id"
    cmd.Parameters.Append cmd.CreateParameter("pCustomer", CalcDbADODB.adVarWChar, CalcDbADODB.adParamInput, 60, "Contoso")

    Set rs = cmd.Execute
    Debug.Print "--- Parameterized Command (Customer='Contoso') ---"
    Do While Not rs.EOF
        Debug.Print "Order", rs.Fields("Id").Value, rs.Fields("Customer").Value, Format$(rs.Fields("Amount").Value, "0.00")
        rs.MoveNext
    Loop
    rs.Close
    Set rs = Nothing

    ' Explicit CalcDbADODB.Recordset.Open
    Set rsSummary = New CalcDbADODB.Recordset
    rsSummary.Open "SELECT COUNT(*) AS Cnt, SUM(Amount) AS Total FROM Orders", cn, CalcDbADODB.adOpenForwardOnly, CalcDbADODB.adLockReadOnly
    Debug.Print "Total Orders: Cnt=" & rsSummary.Fields("Cnt").Value & ", Sum=" & Format$(rsSummary.Fields("Total").Value, "0.00")

Cleanup:
    Dim errNum As Long
    Dim errDesc As String
    errNum = Err.Number
    errDesc = Err.Description
    On Error Resume Next
    If Not rsSummary Is Nothing Then
        If rsSummary.State <> CalcDbADODB.adStateClosed Then rsSummary.Close
    End If
    If Not rs Is Nothing Then
        If rs.State <> CalcDbADODB.adStateClosed Then rs.Close
    End If
    If Not cn Is Nothing Then
        If cn.State <> CalcDbADODB.adStateClosed Then cn.Close
    End If
    Set rsSummary = Nothing
    Set rs = Nothing
    Set cmd = Nothing
    Set cn = Nothing
    SafeDeleteFile dbPath
    On Error GoTo 0
    If errNum <> 0 Then Err.Raise errNum, "AdoExample_EarlyBound", errDesc
End Sub

' -----------------------------------------------------------------------------
' 2. Late-bound ADO: CreateObject("CalcDb.Connection") with zero References
' -----------------------------------------------------------------------------
Public Sub AdoExample_LateBound()
    Const adOpenForwardOnly As Long = 0
    Const adLockReadOnly As Long = 1

    Dim cn As Object
    Dim rs As Object
    Dim dbPath As String

    dbPath = TempFilePath("CalcDb_AdoLate.accdb")
    SafeDeleteFile dbPath

    On Error GoTo Cleanup

    CreateEmptyAccdb dbPath

    Set cn = CreateObject("CalcDb.Connection")
    cn.Open "Provider=Microsoft.ACE.OLEDB.12.0;Data Source=" & dbPath & ";"
    cn.Execute "CREATE TABLE Ping (Id LONG PRIMARY KEY, Msg TEXT(50))"
    cn.Execute "INSERT INTO Ping VALUES (1, 'Hello from CalcDb.Connection')"

    Set rs = CreateObject("CalcDb.Recordset")
    rs.Open "SELECT Id, Msg FROM Ping", cn, adOpenForwardOnly, adLockReadOnly
    Do While Not rs.EOF
        Debug.Print "LateBound ADO:", rs.Fields("Id").Value, rs.Fields("Msg").Value
        rs.MoveNext
    Loop

Cleanup:
    Dim errNum As Long
    Dim errDesc As String
    errNum = Err.Number
    errDesc = Err.Description
    On Error Resume Next
    If Not rs Is Nothing Then
        If rs.State <> 0 Then rs.Close
    End If
    If Not cn Is Nothing Then
        If cn.State <> 0 Then cn.Close
    End If
    Set rs = Nothing
    Set cn = Nothing
    SafeDeleteFile dbPath
    On Error GoTo 0
    If errNum <> 0 Then Err.Raise errNum, "AdoExample_LateBound", errDesc
End Sub
