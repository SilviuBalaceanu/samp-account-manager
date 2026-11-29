//! SampHeadlessClient: client SA-MP fara grafica. Un proces = o sesiune.
//! Protocol WPF <-> Rust: JSON Lines. stdin: comenzi, stdout: evenimente. stderr: nefolosit.
//! Comenzi: {"cmd":"connect","host":"..","port":7777,"nick":"..","password":"..","serverPassword":".."}
//!          {"cmd":"disconnect"}

mod auth_table;
mod bitstream;
mod client;
mod json;
mod reliability;
mod tables;
mod transport;
mod types;

use std::io::BufRead;
use std::net::{Ipv4Addr, SocketAddrV4, ToSocketAddrs};
use std::sync::mpsc;
use std::time::Duration;

use json::{get_num, get_str, Obj};

fn session_id_from_args() -> String {
    let a: Vec<String> = std::env::args().collect();
    for i in 0..a.len() {
        if a[i] == "--session-id" {
            if let Some(v) = a.get(i + 1) {
                return v.clone();
            }
        }
    }
    "unknown".to_string()
}

/// IP-ul local al interfatei VPN (tunelul WireGuard) prin care trebuie sa iasa trafic.
/// Socketul UDP va fi legat (bind) de acest IP, nu de 0.0.0.0.
fn parse_bind_ip(args: &[String]) -> Option<Ipv4Addr> {
    for i in 0..args.len() {
        if args[i] == "--bind-ip" {
            if let Some(v) = args.get(i + 1) {
                return v.parse::<Ipv4Addr>().ok();
            }
        }
    }
    None
}

fn bind_ip_from_args() -> Option<Ipv4Addr> {
    let a: Vec<String> = std::env::args().collect();
    parse_bind_ip(&a)
}

/// Indicele interfatei Windows (Wintun) la care trebuie legat socketul UDP.
fn parse_bind_if(args: &[String]) -> Option<u32> {
    for i in 0..args.len() {
        if args[i] == "--bind-if" {
            return args.get(i + 1).and_then(|v| v.parse::<u32>().ok());
        }
    }
    None
}

fn main() {
    let sid = session_id_from_args();
    let out = client::Out::new(&sid);
    out.event("ClientStarted", Obj::new().int("pid", std::process::id() as i64).str("version", env!("CARGO_PKG_VERSION")));

    // thread de citire stdin; la EOF (WPF a murit) trimitem disconnect, ca sa nu ramana procese orfane
    let (tx, rx) = mpsc::channel();
    std::thread::spawn(move || {
        let stdin = std::io::stdin();
        for line in stdin.lock().lines() {
            let Ok(line) = line else { break };
            if line.trim().is_empty() {
                continue;
            }
            match json::parse_object(&line) {
                Ok(o) => {
                    if tx.send(o).is_err() {
                        return;
                    }
                }
                Err(_) => {}
            }
        }
        let mut o = json::Object::new();
        o.insert("cmd".into(), json::Value::Str("disconnect".into()));
        o.insert("eof".into(), json::Value::Bool(true));
        let _ = tx.send(o);
    });

    // asteptam comanda connect
    let cfg = loop {
        match rx.recv_timeout(Duration::from_secs(30)) {
            Ok(cmd) => match get_str(&cmd, "cmd") {
                Some("connect") => {
                    let host = get_str(&cmd, "host").unwrap_or("");
                    let port = get_num(&cmd, "port").unwrap_or(7777.0) as u16;
                    let nick = get_str(&cmd, "nick").unwrap_or("").to_string();
                    if nick.is_empty() || nick.len() > 24 {
                        out.event("ConnectionError", Obj::new().str("code", "InvalidNick").str("message", "nickname gol sau mai lung de 24 caractere"));
                        out.event("Disconnected", Obj::new().str("reason", "Local").str("message", "configuratie invalida"));
                        return;
                    }
                    let addr: Option<SocketAddrV4> = (host, port).to_socket_addrs().ok().and_then(|it| {
                        it.filter_map(|a| match a {
                            std::net::SocketAddr::V4(v4) => Some(v4),
                            _ => None,
                        })
                        .next()
                    });
                    let Some(server) = addr else {
                        out.event("ConnectionError", Obj::new().str("code", "DnsError").str("message", &format!("nu pot rezolva {host}")));
                        out.event("Disconnected", Obj::new().str("reason", "AttemptFailed").str("message", "DNS esuat"));
                        return;
                    };
                    break client::Config {
                        session_id: sid.clone(),
                        server,
                        bind_ip: bind_ip_from_args(),
                        bind_if: parse_bind_if(&std::env::args().collect::<Vec<_>>()),
                        nick,
                        password: get_str(&cmd, "password").unwrap_or("").to_string(),
                        server_password: get_str(&cmd, "serverPassword").filter(|s| !s.is_empty()).map(|s| s.to_string()),
                    };
                }
                Some("disconnect") => {
                    out.event("Disconnected", Obj::new().str("reason", "Local").str("message", "deconectat inainte de conectare"));
                    return;
                }
                _ => {}
            },
            Err(_) => {
                out.event("ConnectionError", Obj::new().str("code", "NoCommand").str("message", "nu a venit nicio comanda connect"));
                return;
            }
        }
    };

    client::run(&cfg, &out, &rx);
}

#[cfg(test)]
mod tests {
    use super::*;

    fn args(v: &[&str]) -> Vec<String> {
        v.iter().map(|s| s.to_string()).collect()
    }

    #[test]
    fn bind_ip_is_parsed_from_argv() {
        let a = args(&["samp_headless_client", "--session-id", "s1", "--bind-ip", "10.5.0.2"]);
        assert_eq!(parse_bind_ip(&a), Some(Ipv4Addr::new(10, 5, 0, 2)));
    }

    #[test]
    fn bind_ip_is_optional_and_invalid_is_ignored() {
        assert_eq!(parse_bind_ip(&args(&["samp_headless_client", "--session-id", "s1"])), None);
        assert_eq!(parse_bind_ip(&args(&["--bind-ip", "not-an-ip"])), None);
        assert_eq!(parse_bind_ip(&args(&["--bind-ip", "999.1.1.1"])), None);
    }
}
