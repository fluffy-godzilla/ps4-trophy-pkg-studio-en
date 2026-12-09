using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;

namespace PkgStudio
{
    /// <summary>
    /// SQLite read/write wrapper based on System.Data.SQLite (x86 mixed-mode, distributed with the PS4_Tools artifact).
    ///
    /// Why P/Invoke to sqlite3.dll is no longer used:
    ///   PkgStudio depends on x86 assemblies such as PS4_Tools.dll, so the process is fixed at 32-bit.
    ///   Native sqlite3.dll architecture/runtime dependencies are error-prone (0x8007000B can cause
    ///   a crash due to an invalid format), whereas this System.Data.SQLite.dll is a mature upstream
    ///   library with a matching architecture and no NuGet requirement.
    ///
    /// The PS4's trophy_local.db is standard SQLite 3 and contains UTF-8 Traditional Chinese
    /// trophy names. System.Data.SQLite handles UTF-8 by default, so no additional marshaling is needed.
    /// </summary>
    internal sealed class Sqlite3 : IDisposable
    {
        private readonly SQLiteConnection conn;

        public Sqlite3(string path, bool readOnly = false)
        {
            if (!File.Exists(path) && readOnly)
                throw new Exception("Database file does not exist: " + path);

            // Use Read Only mode for read-only access to prevent accidental writes; disable pooling to avoid locking the file.
            string cs = "Data Source=" + path + ";Version=3;";
            if (readOnly) cs += "Read Only=True;";
            conn = new SQLiteConnection(cs);
            conn.Open();
        }

        /// <summary>Executes INSERT/UPDATE/DELETE.</summary>
        public void Exec(string sql)
        {
            using (SQLiteCommand cmd = (SQLiteCommand)new SQLiteCommand("", conn))
            {
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Runs SELECT and returns the rows; the first row contains column names (callers iterate data starting at i=1).
        /// </summary>
        public List<string[]> Query(string sql)
        {
            var rows = new List<string[]>();
            using (SQLiteCommand cmd = (SQLiteCommand)new SQLiteCommand("", conn))
            {
                cmd.CommandText = sql;
                using (SQLiteDataReader rd = cmd.ExecuteReader())
                {
                    // First row: column names.
                    var header = new string[rd.FieldCount];
                    for (int c = 0; c < rd.FieldCount; c++) header[c] = rd.GetName(c);
                    rows.Add(header);

                    while (rd.Read())
                    {
                        var row = new string[rd.FieldCount];
                        for (int c = 0; c < rd.FieldCount; c++)
                            row[c] = rd.IsDBNull(c) ? "" : rd.GetValue(c).ToString();
                        rows.Add(row);
                    }
                }
            }
            return rows;
        }

        /// <summary>Gets a single value (first row, first column); returns null if there are no results.</summary>
        public string Scalar(string sql)
        {
            using (SQLiteCommand cmd = (SQLiteCommand)new SQLiteCommand("", conn))
            {
                cmd.CommandText = sql;
                object v = cmd.ExecuteScalar();
                return v == null || v == DBNull.Value ? null : v.ToString();
            }
        }

        public void Dispose()
        {
            if (conn != null)
            {
                conn.Close();
                conn.Dispose();
            }
        }
    }
}
