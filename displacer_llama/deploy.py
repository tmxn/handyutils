"""Deploy displacer_llama to the game PC over SSH (paramiko SFTP).

Usage:  python deploy.py [--host 192.168.18.128] [--user alan]
Password: env DISPLACER_SSH_PASS, else --password, else "1" (this setup only).
"""
import argparse, os, paramiko

p = argparse.ArgumentParser()
p.add_argument("--host", default="192.168.18.128")
p.add_argument("--user", default="alan")
p.add_argument("--password", default=os.environ.get("DISPLACER_SSH_PASS", "1"))
p.add_argument("--remote-dir", default=r"C:\ProgramData\displacer_llama")
a = p.parse_args()

HERE = os.path.dirname(os.path.abspath(__file__))
c = paramiko.SSHClient(); c.set_missing_host_key_policy(paramiko.AutoAddPolicy())
c.connect(a.host, username=a.user, password=a.password, timeout=15)
_, out, err = c.exec_command(f'mkdir "{a.remote_dir}" 2>nul & echo ok')
print(out.read().decode().strip(), err.read().decode().strip())
sftp = c.open_sftp()
remote_files = set(sftp.listdir(a.remote_dir))
for name in ["publish/displacer_llama.exe", "install.ps1"]:
    sftp.put(os.path.join(HERE, *name.replace("/", os.sep).split(os.sep)),
             f"{a.remote_dir}\\{name.split('/')[-1]}")
    print("uploaded", name)
for name in ["displacer.txt", "llama.txt", "games.txt"]:
    remote_path = f"{a.remote_dir}\\{name}"
    if name in remote_files:
        print("preserved existing", name)
        continue
    sftp.put(os.path.join(HERE, name), remote_path)
    print("uploaded new", name)
sftp.close()
_, out, err = c.exec_command(f'dir /b "{a.remote_dir}"')
print(out.read().decode())
c.close()
print("DONE")
