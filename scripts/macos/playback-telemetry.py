#!/opt/homebrew/bin/python3
"""uWatchTube read-only synthetic playback and dependency monitor; 48h rolling JSONL."""
import datetime
import json
import os
import re
import socket
import subprocess
import time
import urllib.request
import urllib.error
from pathlib import Path

APP=Path(os.path.expanduser("~/Applications/uWatchTube"))
LOG=APP/"data/logs"
STATE=APP/"data/state"
BASE="http://127.0.0.1:8080"
def _public():
    try: return (APP/"data"/"zrok-url.txt").read_text().strip().rstrip("/")
    except OSError: return ""
PUBLIC=_public()
SGT=datetime.timezone(datetime.timedelta(hours=8))
TTL=48*3600
MAX_HOURLY=2000000

def ms(start):
    return round((time.monotonic()-start)*1000)

def kind(ex):
    if isinstance(ex,(TimeoutError,socket.timeout)):return "timeout"
    if isinstance(ex,urllib.error.HTTPError):return "http_error"
    if isinstance(ex,urllib.error.URLError):return type(ex.reason).__name__
    return type(ex).__name__

def probe_http(url,timeout=5,stream=False):
    start=time.monotonic()
    headers={"User-Agent":"uWatchTube-AvailabilityProbe/1.0"}
    if stream:headers["Range"]="bytes=0-1023"
    try:
        req=urllib.request.Request(url,headers=headers)
        with urllib.request.urlopen(req,timeout=timeout) as resp:
            size=1024 if stream else 50000
            body=resp.read(size)
            data={"ok":200<=resp.status<300,"http":resp.status,"ms":ms(start),"bytes":len(body)}
            if stream:
                data["ok"]=resp.status==206 and len(body)==1024 and "video/mp4" in resp.headers.get("Content-Type","")
                data["range_valid"]=data["ok"]
            else:data["_body"]=body
            return data
    except urllib.error.HTTPError as ex:
        return {"ok":False,"http":ex.code,"ms":ms(start),"error":"http_error"}
    except Exception as ex:
        return {"ok":False,"ms":ms(start),"error":kind(ex)}

def env(key):
    try:
        for line in (APP/"config/uwatchtube.env").read_text().splitlines():
            if not line.strip().startswith("#") and "=" in line:
                k,v=line.split("=",1)
                if k.strip()==key:return v.strip().strip('"').strip("'")
    except OSError:pass
    return ""

def db_probe():
    """Local SQLite database health (the SQL Server host was decommissioned)."""
    import sqlite3
    path=APP/"data"/"uwatchtube.db"
    start=time.monotonic()
    if not path.is_file():return {"ok":False,"error":"db_file_missing"},None
    try:
        con=sqlite3.connect(f"file:{path}?mode=ro",uri=True,timeout=3)
        n=con.execute("SELECT COUNT(*) FROM Videos").fetchone()[0]
        con.close()
        return {"ok":True,"videos":int(n),"query_ms":ms(start)},None
    except Exception as ex:return {"ok":False,"query_ms":ms(start),"error":kind(ex)},None

def sql_waits(handle):
    if not handle:return {"available":False}
    try:
        cur=handle[1]
        cur.execute("SELECT TOP(8) blocking_session_id,wait_type,wait_time FROM sys.dm_exec_requests WHERE database_id=DB_ID() AND session_id<>@@SPID ORDER BY wait_time DESC")
        rows=cur.fetchall()
        return {"available":True,"sessions":len(rows),
                "waits":[{"blocked_by":int(r[0] or 0),"type":str(r[1] or "none")[:48],"wait_ms":int(r[2] or 0)} for r in rows]}
    except Exception as ex:return {"available":False,"error":kind(ex)}

def nas_probe():
    start=time.monotonic()
    try:
        r=subprocess.run(["/usr/bin/stat","-f","%m","/Volumes/UWatchTubeMedia/media"],capture_output=True,timeout=3)
        return {"ok":r.returncode==0,"ms":ms(start)}
    except Exception as ex:return {"ok":False,"ms":ms(start),"error":kind(ex)}

def process_probe():
    try:
        import psutil
        for p in psutil.process_iter(["pid","name"]):
            if p.info["name"]=="UWatchTube.Api":
                c=psutil.Process(p.pid)
                conns=c.net_connections(kind="tcp")
                return {"running":True,"pid":c.pid,"rss_mb":round(c.memory_info().rss/1048576,1),
                        "threads":c.num_threads(),"sql_connections":sum(1 for item in conns if item.raddr and item.raddr.port==1433)}
        return {"running":False}
    except Exception as ex:return {"error":kind(ex)}

def fixture_id():
    try:
        v=json.loads((STATE/"playback-telemetry-fixture.json").read_text())["id"]
        return v if re.fullmatch("[0-9a-fA-F-]{36}",v) else ""
    except (OSError,ValueError,KeyError,TypeError):return ""

def write_id(value):
    if not re.fullmatch("[0-9a-fA-F-]{36}",value):return
    STATE.mkdir(exist_ok=True,parents=True)
    p=STATE/"playback-telemetry-fixture.json"
    t=p.with_suffix(".tmp")
    t.write_text(json.dumps({"id":value}))
    os.replace(t,p)

def snapshot():
    try:
        p=STATE/"diagnostics.snapshot"
        d=json.loads(p.read_text())
        return {"age_sec":round(time.time()-p.stat().st_mtime),"storage":d.get("storageState"),
                "storage_verified":d.get("storageVerified"),"database_ok":d.get("databaseOk"),
                "available_media":d.get("videosAvailable"),"unavailable_media":d.get("videosUnavailableDueToStorage")}
    except Exception as ex:return {"error":kind(ex)}

def run():
    now=datetime.datetime.now(SGT)
    record={"time_sgt":now.isoformat(timespec="seconds"),"schema":1}
    health=probe_http(BASE+"/api/v1/health",3)
    health.pop("_body",None)
    record["health"]=health
    library=probe_http(BASE+"/api/v1/videos?watched=all&pageSize=8&sort=downloadedAt",6)
    body=library.pop("_body",b"")
    record["library"]=library
    identifier=fixture_id()
    if library.get("ok") and body:
        try:
            data=json.loads(body)
            record["library"]["total"]=int(data.get("total",-1))
            for item in data.get("items",[]):
                if item.get("mediaAvailable") is True:
                    candidate=str(item.get("id",""))
                    if re.fullmatch("[0-9a-fA-F-]{36}",candidate):
                        identifier=candidate
                        write_id(identifier)
                        break
        except (ValueError,TypeError):record["library"]["json_error"]=True
    if identifier:
        route=BASE+"/api/v1/videos/"+identifier
        detail=probe_http(route,5)
        detail.pop("_body",None)
        record["detail"]=detail
        record["stream"]=probe_http(route+"/stream",6,True)
        if now.minute%5==0:
            record["public_stream"]=probe_http(PUBLIC+"/api/v1/videos/"+identifier+"/stream",8,True)
    db,handle=db_probe()
    record["sql"]=db
    record["nas"]=nas_probe()
    record["process"]=process_probe()
    record["snapshot"]=snapshot()
    failed=any(not record[key].get("ok",False) for key in ("health","library","detail","stream","public_stream","sql","nas") if key in record)
    if failed:record["sql_waits"]=sql_waits(handle)
    if handle:
        try:handle[0].close()
        except Exception:pass
    record["outcome"]="degraded" if failed else "ok"
    return record

def append(record):
    LOG.mkdir(parents=True,exist_ok=True)
    cutoff=time.time()-TTL
    removed=0
    # Keep both synthetic telemetry and the application rolling Serilog files for at most 48h.
    candidates=list(LOG.glob("playback-telemetry-????????-??.jsonl"))
    candidates += [p for p in LOG.glob("uwatchtube-*.log") if re.fullmatch(r"uwatchtube-[0-9]{8}(_[0-9]+)?\.log",p.name)]
    for p in candidates:
        try:
            if p.is_file() and p.stat().st_mtime<cutoff:
                p.unlink()
                removed+=1
        except OSError:pass
    p=LOG/("playback-telemetry-"+datetime.datetime.now(SGT).strftime("%Y%m%d-%H")+".jsonl")
    line=json.dumps(record,separators=(",",":"),ensure_ascii=True)+"\n"
    if p.exists() and p.stat().st_size+len(line)>MAX_HOURLY:
        p.write_text("")
    with p.open("a",encoding="utf8") as f:f.write(line)
    print("TELEMETRY",p.name,record.get("outcome"),"retention_hours=48","pruned="+str(removed))
    return p

def main():
    try:
        record=run()
        append(record)
        print("HEALTH",record.get("health",{}).get("http"),"LIBRARY",record.get("library",{}).get("http"),"STREAM",record.get("stream",{}).get("http"),"DB",record.get("sql",{}).get("ok"))
        return 0
    except Exception as ex:
        try:append({"time_sgt":datetime.datetime.now(SGT).isoformat(),"schema":1,"outcome":"probe_failed","error":kind(ex)})
        except Exception:pass
        print("PROBE_ERROR",kind(ex))
        return 1

if __name__=="__main__":raise SystemExit(main())
