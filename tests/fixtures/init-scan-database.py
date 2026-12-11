"""Initialize an isolated CI PostgreSQL database with the actual installer grants."""
import pathlib
import subprocess

root = pathlib.Path(__file__).resolve().parents[2]
base = ["psql", "-X", "-v", "ON_ERROR_STOP=1", "-h", "127.0.0.1",
        "-p", "5432", "-U", "postgres", "-d", "fileexport"]
subprocess.run(base + ["-c", "CREATE ROLE fileexport_api LOGIN PASSWORD 'test-api'; CREATE ROLE fileexport_scan LOGIN PASSWORD 'test-scan';"], check=True)
for migration in sorted((root / "src/Server/Migrations").glob("*.sql")):
    subprocess.run(base + ["-f", str(migration)], check=True)
installer = (root / "deploy/windows/Install-FileExportVm.ps1").read_text(encoding="utf-8-sig")
start = installer.index("REVOKE ALL ON DATABASE fileexport FROM PUBLIC;")
end = installer.index("\n'@", start)
subprocess.run(base, input=installer[start:end] + "\n", text=True, check=True)
