#if WINDOWS
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using TfsDesktop;

// Explicit integration test. Only disposable databases on loopback or a new LocalDB instance.
internal static class DatabaseTest
{
    internal static async Task Run(string tool)
    {
        tool=Path.GetFullPath(tool);
        var dir=Directory.CreateTempSubdirectory("NoTFS-db-");
        string root=dir.FullName, bin=Path.GetDirectoryName(tool)!;
        string PathOf(string name)=>Path.Combine(root,name);
        string Program(string name)=>Path.Combine(bin,name+".exe");
        var engine=Array.FindIndex(TfsDesktop.DatabaseSource.Tools,n=>n.Equals(Path.GetFileName(tool),StringComparison.OrdinalIgnoreCase));
        if(engine<0) throw new ArgumentException();
        bool pg=engine==0,sql=engine==3,maria=engine==2;
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        string port=((IPEndPoint)listener.LocalEndpoint).Port.ToString();
        listener.Stop();
        string instance="NoTFS"+Guid.NewGuid().ToString("N"), pw="Tmp_"+Guid.NewGuid().ToString("N")+"!4";
        string server=sql?@"(localdb)\"+instance:port;
        string user=pg?"postgres":sql?"":"root";
        string data=PathOf("data"),auth=PathOf("client.ini"),export=dir.CreateSubdirectory("export").FullName;
        string? config=pg || sql ? null : auth;
        string[] connect=pg ? ["-X","-w","-U",user,"-h","127.0.0.1","-p",port,"-v","ON_ERROR_STOP=1","-At"] :
            sql ? ["-E","-b","-h","-1","-W","-S",server] :
            ["--defaults-file="+auth,"--host=127.0.0.1","--port="+port,"-u",user,"-N","-B"];
        string client=pg?Program("psql"):sql?tool:Program(maria?"mariadb":"mysql");
        async Task<string> Run(string exe,string[] args,string? input=null)
        {
            var start=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
                RedirectStandardError=true,RedirectStandardOutput=true};
            foreach(var arg in args) start.ArgumentList.Add(arg);
            start.Environment["TFS_DB_FIXTURE"]=root;
            using var p=Process.Start(start)!;
            var output=p.StandardOutput.ReadToEndAsync();
            var error=p.StandardError.ReadToEndAsync();
            if(input!=null) await p.StandardInput.WriteLineAsync(input);
            p.StandardInput.Close();
            try { await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(120)); }
            catch { if(!p.HasExited) p.Kill(true); throw; }
            var result=await output;
            if(p.ExitCode!=0) throw new Exception(Path.GetFileName(exe)+": "+(result+await error).Replace(pw,"***"));
            return result.Trim();
        }
        Task<string> Query(string statement,string? db=null)=>Run(client,pg?
            [..connect,"-d",db??"postgres","-c",statement] : sql?
            [..connect,"-d",db??"master","-Q","SET NOCOUNT ON; "+statement]:
            [..connect,"-D",db??"mysql","-e",statement]);
        string DbPath(string name)=>PathOf(name).Replace("'","''");
        string create=sql?$"CREATE DATABASE ledger ON (NAME=fixture,FILENAME=N'{DbPath("test.mdf")}') LOG ON (NAME=testlog,FILENAME=N'{DbPath("test.ldf")}')":"CREATE DATABASE ledger";
        Process? service=null;
        bool started=false;
        try
        {
            if(pg)
            {
                File.WriteAllText(auth,pw);
                await Run(Program("initdb"),["-D",data,"-U",user,"-A","scram-sha-256","--pwfile="+auth,"-E","UTF8","--locale=C"]);
                File.WriteAllText(auth,$"127.0.0.1:{port}:*:{user}:{pw}\n");
                Environment.SetEnvironmentVariable("PGPASSFILE",auth);
                // The server inherits pg_ctl's handles. Do not wait for EOF on a redirected pipe.
                using var start=Process.Start(new ProcessStartInfo(Program("pg_ctl")){UseShellExecute=false,CreateNoWindow=true,
                    ArgumentList={"-D",data,"-l",PathOf("server.log"),"-o","-h 127.0.0.1 -p "+port,"-w","start"}})!;
                await start.WaitForExitAsync();
                if(start.ExitCode!=0) throw new Exception("Test PostgreSQL failed to start");
                started=true;
            }
            else if(sql)
            {
                await Run("sqllocaldb",["create",instance]);
                started=true;
                await Run("sqllocaldb",["start",instance]);
            }
            else
            {
                File.WriteAllText(auth,"[client]\npassword="+pw+"\n");
                if(maria) await Run(Program("mariadb-install-db"),["--datadir="+data,"--password="+pw,"--port="+port]);
                else
                {
                    await Run(Program("mysqld"),["--no-defaults","--initialize","--datadir="+data]);
                    File.WriteAllText(PathOf("setup.sql"),$"ALTER USER 'root'@'localhost' IDENTIFIED BY '{pw}';\n");
                }
                var start=new ProcessStartInfo(Program(maria?"mariadbd":"mysqld")){UseShellExecute=false,CreateNoWindow=true,
                    ArgumentList={"--no-defaults","--bind-address=127.0.0.1","--port="+port,"--datadir="+data,"--log-error="+PathOf("db.log")}};
                if(!maria)
                {
                    start.ArgumentList.Add("--mysqlx=OFF");
                    start.ArgumentList.Add("--init-file="+PathOf("setup.sql"));
                }
                service=Process.Start(start)!;
                for(int i=0;;i++)
                {
                    if(service.HasExited) throw new Exception(File.ReadAllText(PathOf("db.log")).Replace(pw,"***"));
                    try { await Query("SELECT 1"); started=true; break; }
                    catch when(i<100) { await Task.Delay(150); }
                }
            }
            var selected=DatabaseSource.Select(tool,"ledger",server,user,config);
            var scheduled=BackupRule.Create(new(-15,"Test","group"),export,"saved","test-passphrase","",false,selected)
                with {Hours=1,RetryBusy=false,Verify=true};
            var journal=new WorkJournal<BackupRule>(root,"fixture","jobs");
            await journal.Save([scheduled]);
            var loaded=(await journal.Read()).Single();
            if(loaded!=scheduled || loaded.NewKey()!="" || !loaded.Verify) throw new Exception("Invalid schedule");
            var source=loaded.Database!;
            await Query(create);
            await Query("CREATE TABLE balances(id INT PRIMARY KEY, amount INT); INSERT INTO balances VALUES (1,0),(2,10000);","ledger");
            string step=sql ? "BEGIN TRANSACTION; UPDATE balances SET amount=amount+1 WHERE id=1; WAITFOR DELAY '00:00:00.025'; UPDATE balances SET amount=amount-1 WHERE id=2; COMMIT;" :
                "BEGIN; UPDATE balances SET amount=amount+1 WHERE id=1; "+(pg?"SELECT pg_sleep(0.025);":"DO SLEEP(0.025);")+" UPDATE balances SET amount=amount-1 WHERE id=2; COMMIT;";
            var writing=Query(string.Concat(Enumerable.Repeat(step,90)),"ledger");
            const string counter="SELECT amount FROM balances WHERE id=1";
            for(int i=0;int.Parse(await Query(counter,"ledger"))==0;i++)
                if(i==40 || writing.IsCompleted) { await writing; throw new Exception("No live writer"); }
            if(writing.IsCompleted) throw new Exception("Writer stopped");
            await source.Export(export,default);
            if(writing.IsCompleted) throw new Exception("Writer ended before export");
            await writing;
            await Run("cargo",["test","--locked","--offline","--release","-p","tfs","--bin","tfs","--","--ignored","database_export_roundtrip"]);
            var dump=Directory.GetFiles(PathOf("restore")).Single();
            if(sql)
            {
                await Query($"RESTORE DATABASE recovered FROM DISK=N'{dump.Replace("'","''")}' WITH CHECKSUM, MOVE 'fixture' TO N'{DbPath("restored.mdf")}',MOVE 'testlog' TO N'{DbPath("restored.ldf")}'");
                await Query("DBCC CHECKDB('recovered') WITH NO_INFOMSGS");
            }
            else
            {
                await Query("CREATE DATABASE recovered");
                if(pg) await Run(Program("pg_restore"),["-w","-h","127.0.0.1","-p",port,"-U",user,"-d","recovered","-e",dump]);
                else await Run(client,[..connect,"recovered"],File.ReadAllText(dump));
            }
            int position=int.Parse(await Query(counter,"recovered"));
            if(position is <=0 or >=90 || await Query(counter,"ledger")!="90" ||
                await Query("SELECT SUM(amount) FROM balances","recovered")!="10000" ||
                await Query("SELECT COUNT(*) FROM balances","recovered")!="2") throw new Exception("Inconsistent recovery");
            Console.WriteLine($"Passed {source.Label}: encrypted round trip, recovered commit {position}/90, both rows, sum 10000.");
        }
        finally
        {
            if(sql && started)
            {
                await Run("sqllocaldb",["stop",instance,"-k"]);
                await Run("sqllocaldb",["delete",instance]);
            }
            if(pg && started) await Run(Program("pg_ctl"),["-D",data,"-m","fast","-w","stop"]);
            if(service!=null)
            {
                if(!service.HasExited && started)
                    await Run(Program(maria?"mariadb-admin":"mysqladmin"),["--defaults-file="+auth,"--host=127.0.0.1","--port="+port,"-u",user,"shutdown"]);
                else if(!service.HasExited) service.Kill(true);
                await service.WaitForExitAsync();
                service.Dispose();
            }
            dir.Delete(true);
        }
    }
}
#endif
