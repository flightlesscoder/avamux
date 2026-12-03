# Ports

What is listening on this computer: on which port, which program it is, who started it, and who can reach it. It
answers "what is on port 3000?", "why is something listening on 0.0.0.0?" and "what is this program connecting to?",
and lets you look the program up, kill it (alone or with everything it started), stop its service, or ask AI about
it. It is a plugin that ships with avamux (off until you switch it on under Settings → Plugins, or `avamux plugin enable ports`) and adds the **Ports** page and the
`avamux ports` commands.

## The page

Each row is one program on one port (its IPv4 and IPv6 sockets together):

- **The port and protocol**, and what the port is usually for (SSH, DNS, IPP printing, mDNS, a dev server…).
- **Who can reach it**, from the address it is bound to: **this computer** only (127.0.0.1, ::1), **one network**
  (one of this computer's addresses: a LAN, a VPN), or **every network** (0.0.0.0, ::). A firewall may still stop
  others; this is what the program asked for.
- **The program**: its name, process id, user and command line; the systemd service it runs as, a Flatpak app, or the
  container that publishes the port (podman and docker are asked, for ports their proxies hold).

The filter finds a port, program, address, user or service. **Listening**, **Connections** or both; **Reachable from a
network only** hides what only this computer can use. **Live** reads them again every few seconds while the page is
shown.

Other users' programs (the system's services) are listed with their user, but which program holds the port takes an
administrator: **Find Owners…** asks for a password (pkexec on Linux, the system's dialog on macOS) and runs `ss`
(`lsof` on macOS) once; the owners are kept for the sockets that are still there.

Each row has:

- **ⓘ Look up**: a window with everything known: the command line, the program file and the package it came from
  (rpm, dpkg or pacman), the folder it runs in, when it started, its memory, its service (its description and whether
  it is enabled), what started it (the chain of parent processes up to the first), and its other ports.
- **Open** `http://localhost:<port>` in the browser (TCP).
- **✦ Ask AI about this…**: AI Chat opens with the details in the message box and a question (what is it, why is it
  running, is it safe to leave it reachable, how to turn it off) to change before sending.
- **✕ Kill…**: asks it to quit (SIGTERM), after saying what it is; **Force** sends SIGKILL instead. When it does not quit
  in a few seconds, avamux offers to force it. Another user's process can be killed as an administrator (it asks).
- **⋮** more: **Kill the Process Tree…** (it and everything it started, the children first), **Stop the Service…**
  (systemd; a system service asks for a password through polkit), Search the Web, Copy, Show the Program in Its Folder.

avamux will not kill the system's first process, itself, or a process it runs inside (that would close it too). A
program run by a service may be started again by it: stopping the service is the lasting way, and the
[Startup](startup.md) page decides whether it starts at login.

## How it reads them

On Linux, from `/proc/net/tcp`, `tcp6`, `udp` and `udp6`, tied to processes through the socket links in
`/proc/<pid>/fd`, and the processes from `/proc/<pid>`: no programs run, so it is quick. On macOS (best effort: written
without a Mac to test on), from `lsof` and `ps`.

## From the command line

```sh
avamux ports list                      # what listens: port, program, user, service, who can reach it
avamux ports list --network            # only what a network can reach
avamux ports list --connections --json
avamux ports who 3000                  # what is on port 3000, and why
avamux ports kill 3000                 # ask whatever listens on 3000 to quit
avamux ports kill 3000 --tree --force  # it and what it started, at once
avamux ports kill --pid 4242
avamux ports owners                    # find the system's programs (asks for a password)
```
