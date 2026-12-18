import Foundation
import CryptoKit
import Darwin

/// Wire protocol shared with the Cardputer firmware (see README "Protocol").
enum Proto {
    static let devicePort: UInt16 = 1234   // Cardputer listens here
    static let macPort: UInt16 = 1235      // this app listens here
    static let magic = "CPR1"
    static let chunkSize = 1400
    static let outW = 240
    static let outH = 135
}

/// Modifier bitmask used on the wire.
struct Mods: OptionSet, Hashable {
    let rawValue: Int
    static let shift = Mods(rawValue: 1)
    static let ctrl  = Mods(rawValue: 2)
    static let opt   = Mods(rawValue: 4)
    static let cmd   = Mods(rawValue: 8)
    static let fn    = Mods(rawValue: 16)
}

enum Crypto {
    static func hmac(key: Data, _ message: String) -> Data {
        Data(HMAC<SHA256>.authenticationCode(for: Data(message.utf8), using: SymmetricKey(data: key)))
    }
    static func hmacHex(key: Data, _ message: String, bytes: Int = 32) -> String {
        let mac = HMAC<SHA256>.authenticationCode(for: Data(message.utf8), using: SymmetricKey(data: key))
        return Data(mac).prefix(bytes).map { String(format: "%02x", $0) }.joined()
    }

    /// Constant-time comparison of two hex strings.
    static func equal(_ a: String, _ b: String) -> Bool {
        let x = Array(a.lowercased().utf8), y = Array(b.lowercased().utf8)
        guard x.count == y.count, !x.isEmpty else { return false }
        var diff: UInt8 = 0
        for i in 0..<x.count { diff |= x[i] ^ y[i] }
        return diff == 0
    }

    static func randomHex(_ n: Int) -> String {
        var b = [UInt8](repeating: 0, count: n)
        _ = SecRandomCopyBytes(kSecRandomDefault, n, &b)
        return b.map { String(format: "%02x", $0) }.joined()
    }

    static func randomBytes(_ n: Int) -> Data {
        var b = [UInt8](repeating: 0, count: n)
        _ = SecRandomCopyBytes(kSecRandomDefault, n, &b)
        return Data(b)
    }
}

extension Data {
    var hex: String { map { String(format: "%02x", $0) }.joined() }
    init?(hex: String) {
        let chars = Array(hex.utf8)
        guard chars.count % 2 == 0 else { return nil }
        var out = Data(capacity: chars.count / 2)
        var i = 0
        while i < chars.count {
            guard let v = UInt8(String(bytes: chars[i..<i+2], encoding: .ascii) ?? "", radix: 16) else { return nil }
            out.append(v); i += 2
        }
        self = out
    }
}

/// A peer address (IPv4).
struct Peer: Hashable {
    var ip: UInt32      // network byte order
    var port: UInt16    // host byte order

    init(_ sa: sockaddr_in) { ip = sa.sin_addr.s_addr; port = UInt16(bigEndian: sa.sin_port) }
    init(ip: UInt32, port: UInt16) { self.ip = ip; self.port = port }

    var sockaddr: sockaddr_in {
        var a = sockaddr_in()
        a.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        a.sin_family = sa_family_t(AF_INET)
        a.sin_port = port.bigEndian
        a.sin_addr.s_addr = ip
        return a
    }

    var ipString: String {
        var addr = in_addr(s_addr: ip)
        var buf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
        inet_ntop(AF_INET, &addr, &buf, socklen_t(INET_ADDRSTRLEN))
        return String(cString: buf)
    }
}

/// Minimal non-blocking UDP socket driven by a DispatchSource.
final class UDPSocket {
    private let fd: Int32
    private var source: DispatchSourceRead?

    init(port: UInt16, queue: DispatchQueue, handler: @escaping (Data, Peer) -> Void) throws {
        fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard fd >= 0 else { throw NSError(domain: "UDP", code: Int(errno), userInfo: [NSLocalizedDescriptionKey: "socket() failed"]) }
        var yes: Int32 = 1
        let sz = socklen_t(MemoryLayout<Int32>.size)
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, sz)
        setsockopt(fd, SOL_SOCKET, SO_REUSEPORT, &yes, sz)
        setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &yes, sz)
        var buf: Int32 = 2 * 1024 * 1024
        setsockopt(fd, SOL_SOCKET, SO_SNDBUF, &buf, sz)
        setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &buf, sz)

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = port.bigEndian
        addr.sin_addr.s_addr = INADDR_ANY
        let r = withUnsafePointer(to: &addr) { p in
            p.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
        }
        guard r == 0 else {
            close(fd)
            throw NSError(domain: "UDP", code: Int(errno), userInfo: [NSLocalizedDescriptionKey: "Port \(port) is in use (is another copy running?)"])
        }
        _ = fcntl(fd, F_SETFL, fcntl(fd, F_GETFL) | O_NONBLOCK)

        let src = DispatchSource.makeReadSource(fileDescriptor: fd, queue: queue)
        let sockFD = self.fd
        src.setEventHandler {
            var buffer = [UInt8](repeating: 0, count: 2048)
            while true {
                var from = sockaddr_in()
                var len = socklen_t(MemoryLayout<sockaddr_in>.size)
                let n = withUnsafeMutablePointer(to: &from) { p in
                    p.withMemoryRebound(to: sockaddr.self, capacity: 1) { recvfrom(sockFD, &buffer, buffer.count, 0, $0, &len) }
                }
                if n <= 0 { break }
                handler(Data(buffer[0..<n]), Peer(from))
            }
        }
        src.resume()
        source = src
    }

    @discardableResult
    func send(_ data: Data, to peer: Peer) -> Bool {
        var a = peer.sockaddr
        let n = data.withUnsafeBytes { raw in
            withUnsafePointer(to: &a) { p in
                p.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    sendto(fd, raw.baseAddress, data.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
        }
        return n == data.count
    }

    func send(_ text: String, to peer: Peer) { send(Data(text.utf8), to: peer) }

    deinit { source?.cancel(); close(fd) }
}

/// Local IPv4 addresses (for display in the UI).
func localIPv4Addresses() -> [String] {
    var result: [String] = []
    var ifaddr: UnsafeMutablePointer<ifaddrs>?
    guard getifaddrs(&ifaddr) == 0, let first = ifaddr else { return [] }
    defer { freeifaddrs(ifaddr) }
    var p: UnsafeMutablePointer<ifaddrs>? = first
    while let ifa = p {
        if let sa = ifa.pointee.ifa_addr, sa.pointee.sa_family == UInt8(AF_INET) {
            let name = String(cString: ifa.pointee.ifa_name)
            if name.hasPrefix("en") || name.hasPrefix("bridge") {
                let sin = sa.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee }
                result.append(Peer(ip: sin.sin_addr.s_addr, port: 0).ipString)
            }
        }
        p = ifa.pointee.ifa_next
    }
    return result
}
