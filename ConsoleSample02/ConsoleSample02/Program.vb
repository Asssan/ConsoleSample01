Imports System
Imports System.Data
Imports System.Threading
Imports System.Threading.Tasks
Imports Microsoft.Data.SqlClient
Imports Oracle.ManagedDataAccess.Client

Module Program
    Sub Main(args As String())
        ' 二重起動防止（日中の間隔実行での重なり防止）
        Dim createdNew As Boolean = False
        Using mutex As New Mutex(True, "Global\OracleToSqlServerSyncBatch", createdNew)
            If Not createdNew Then
                Console.WriteLine("すでにバッチが実行中のためスキップします。")
                Return
            End If

            RunBatchAsync().GetAwaiter().GetResult()
        End Using
    End Sub

    Private Async Function RunBatchAsync() As Task
        Dim oracleConnStr As String = "User Id=ora_user;Password=ora_pass;Data Source=localhost:1521/XEPDB1;"
        Dim sqlServerConnStr As String = "Server=localhost;Database=TargetDB;User Id=sa;Password=sql_pass;TrustServerCertificate=True;"

        Console.WriteLine($"[{DateTime.Now:yyyy/MM/dd HH:mm:ss}] 定期同期バッチを開始します...")

        Try
            Using oraConn As New OracleConnection(oracleConnStr),
                  sqlConn As New SqlConnection(sqlServerConnStr)

                Await oraConn.OpenAsync()
                Await sqlConn.OpenAsync()

                ' 1. SQL Serverの列と完全に一致させたDataTableを用意
                Dim targetTable As DataTable = CreateTargetDataTable()

                ' 2. Oracleから読み取り、メモリ上で加工してDataTableに詰める（この間SQL Serverは一切ロックしない）
                Dim selectSql As String = "SELECT EMP_CD, SEI_KJ, MEI_KJ, BASE_PAY, DEL_FLG FROM M_SHAIN"
                Using oraCmd As New OracleCommand(selectSql, oraConn)
                    Using reader As OracleDataReader = Await oraCmd.ExecuteReaderAsync()
                        While Await reader.ReadAsync()
                            Dim delFlg As String = If(reader.IsDBNull("DEL_FLG"), "0", reader.GetString("DEL_FLG"))
                            If delFlg = "1" Then
                                Continue While
                            End If

                            Dim empCd As String = reader.GetString("EMP_CD").Trim()
                            Dim sei As String = If(reader.IsDBNull("SEI_KJ"), "", reader.GetString("SEI_KJ").Trim())
                            Dim mei As String = If(reader.IsDBNull("MEI_KJ"), "", reader.GetString("MEI_KJ").Trim())
                            Dim basePay As Decimal = If(reader.IsDBNull("BASE_PAY"), 0D, reader.GetDecimal("BASE_PAY"))

                            Dim row As DataRow = targetTable.NewRow()
                            row("EmployeeCode") = empCd
                            row("FullName") = $"{sei} {mei}".Trim()
                            row("AnnualSalary") = basePay * 12D
                            row("UpdatedAt") = DateTime.Now
                            targetTable.Rows.Add(row)
                        End While
                    End Using
                End Using

                ' 対象データが0件ならSQL Serverに接続せず終了
                If targetTable.Rows.Count = 0 Then
                    Console.WriteLine("登録対象のデータがありませんでした。")
                    Return
                End If

                ' 3. 加工完了後、SQL Serverのトランザクションを開始して一瞬で一括書き込み
                Using transaction As SqlTransaction = sqlConn.BeginTransaction()
                    Try
                        ' Defaultオプションを指定することで、テーブルロックではなく行ロックで動作する
                        Using bulkCopy As New SqlBulkCopy(sqlConn, SqlBulkCopyOptions.Default, transaction)
                            bulkCopy.DestinationTableName = "Employees"
                            Await bulkCopy.WriteToServerAsync(targetTable)
                        End Using

                        ' 一瞬でコミットしてロック即解放
                        Await transaction.CommitAsync()
                        Console.WriteLine($"[{DateTime.Now:yyyy/MM/dd HH:mm:ss}] 正常終了: {targetTable.Rows.Count} 件登録しました。")

                    Catch ex As Exception
                        transaction.Rollback()
                        Throw
                    End Try
                End Using
            End Using

        Catch ex As Exception
            Console.Error.WriteLine($"[{DateTime.Now:yyyy/MM/dd HH:mm:ss}] エラー発生: {ex.Message}")
            Environment.ExitCode = 1
        End Try
    End Function

    Private Function CreateTargetDataTable() As DataTable
        Dim dt As New DataTable()
        dt.Columns.Add("EmployeeCode", GetType(String))
        dt.Columns.Add("FullName", GetType(String))
        dt.Columns.Add("AnnualSalary", GetType(Decimal))
        dt.Columns.Add("UpdatedAt", GetType(DateTime))
        Return dt
    End Function
End Module
