using System.Text;
using AirBridge.Server.Security;
using Org.BouncyCastle.Crypto.Parameters;

namespace AirBridge.Tests;

/// <summary>
/// The same inputs and expected outputs as AirBridge.Mobile/src/services/e2e.test.ts: the laptop
/// (C#) and the phone (JavaScript) implementations must agree byte for byte.
/// </summary>
public sealed class CryptoVectorTests
{
    static byte[] Fill(int n, byte v) => Enumerable.Repeat(v, n).ToArray();
    static string Hex(byte[] b) => Convert.ToHexStringLower(b);
    static byte[] Pub(byte[] priv) => new X25519PrivateKeyParameters(priv).GeneratePublicKey().GetEncoded();

    [Fact]
    public void Vectors_MatchThePhoneImplementation()
    {
        byte[] privP = Fill(32, 1), privL = Fill(32, 2), nP = Fill(32, 3), nL = Fill(32, 4);
        var pubP = Pub(privP);
        var pubL = Pub(privL);
        var shared = E2E.Agree(privP, pubL);
        Assert.Equal(Hex(shared), Hex(E2E.Agree(privL, pubP)));
        var cred = E2E.DeviceCredential(shared, pubP, pubL, nP, nL);
        var e16p = Fill(16, 5);
        var e16l = Fill(16, 6);
        var th = E2E.Transcript("dev1", pubP, e16p, pubL, e16l);
        var (auth, p2l, l2p) = E2E.SessionKeys(shared, cred, th);
        var fk = E2E.FileKey(p2l, Fill(32, 7), "tx1");
        var chunk = E2E.Seal(fk, E2E.ChunkNonce(3), Encoding.UTF8.GetBytes("hello"), E2E.ChunkAd("tx1", 3, 4));

        Assert.Equal("a4e09292b651c278b9772c569f5fa9bb13d906b46ab68c9df9dc2b4409f8a209", Hex(pubP));
        Assert.Equal("ce8d3ad1ccb633ec7b70c17814a5c76ecd029685050d344745ba05870e587d59", Hex(pubL));
        Assert.Equal("2ed76ab549b1e73c031eb49c9448f0798aea81b698279a0c3dc3e49fbfc4b953", Hex(shared));
        Assert.Equal("7f798cc50b305b96cec760ec5f3011939351efd41edce12fac65bc003190ca70", Hex(E2E.PairCommit(pubL, pubP, nL)));
        Assert.Equal("668010", E2E.PairCode(shared, pubP, pubL, nP, nL));
        Assert.Equal("bf58260599fdd09079a9ff34af506851452f5e3117e5d23ef4f00da7557b0b07", Hex(cred));
        Assert.Equal("f2d521370e4420de3da921337b227a6558612000ae178425cb2256b02522d4ba", Hex(E2E.OpenMac(cred, "dev1", pubP, e16p)));
        Assert.Equal("80c1d9f03cf64991db3ae58da6321e6393024f2816cdcc06a24b4ee4d7ed28ae", Hex(th));
        Assert.Equal("06203d70c307637a4b1d25a9c46ae1a84b2b54354d12ed2e5c0210a62c61f023", Hex(E2E.OpenOkMac(cred, th, "sid1")));
        Assert.Equal("6971cde82dd7464a8cfd979a52fa335f893032ad19771f275f15a449e76903f1", Hex(auth));
        Assert.Equal("08219a0883441e7a85e180f93f615ab6648cf54bd75e4817a5888db2b8d18155", Hex(p2l));
        Assert.Equal("b3b7788c71baa68ffa0c63e238d261ad9e8daab86df77e4debbc79d444fb8190", Hex(l2p));
        Assert.Equal("GuyWk8QGoUk1fSKOIa6HS-n2ksusfdV1WHUHZgh8G3I", E2E.RequestSignature(auth, "post", "/api/x?y=1", "nonce", "-"));
        Assert.Equal("AB-rpc-v2|res|sid1|n1", Encoding.UTF8.GetString(E2E.RpcAd(false, "sid1", "n1")));
        Assert.Equal("AB-ws-v2|l2p|sid1|7", Encoding.UTF8.GetString(E2E.WsAd(true, "sid1", 7)));
        Assert.Equal("3a919be2f3e4185047118dc244a8fa8b8a85a58e48522316f60b6f6ac83048a4", Hex(fk));
        Assert.Equal("c1baac8b48cf4daaab04a427d44f4afd521c898c49", Hex(chunk));
    }

    [Fact]
    public void Chunks_TamperedReorderedTruncatedOrWrongKey_NeverDecrypt()
    {
        var key = Fill(32, 9);
        var c1 = E2E.Seal(key, E2E.ChunkNonce(1), Fill(100, 1), E2E.ChunkAd("t", 1, 3));
        Assert.Equal(Fill(100, 1), E2E.Open(key, E2E.ChunkNonce(1), c1, E2E.ChunkAd("t", 1, 3)));
        var flipped = (byte[])c1.Clone();
        flipped[10] ^= 1;
        Assert.Null(E2E.Open(key, E2E.ChunkNonce(1), flipped, E2E.ChunkAd("t", 1, 3)));
        Assert.Null(E2E.Open(key, E2E.ChunkNonce(2), c1, E2E.ChunkAd("t", 2, 3)));
        Assert.Null(E2E.Open(key, E2E.ChunkNonce(1), c1, E2E.ChunkAd("t", 1, 2)));
        Assert.Null(E2E.Open(key, E2E.ChunkNonce(1), c1, E2E.ChunkAd("other", 1, 3)));
        Assert.Null(E2E.Open(Fill(32, 8), E2E.ChunkNonce(1), c1, E2E.ChunkAd("t", 1, 3)));
        Assert.Null(E2E.Open(key, E2E.ChunkNonce(1), c1[..^1], E2E.ChunkAd("t", 1, 3)));
    }

    [Fact]
    public void LowOrderPublicKeys_AreRejected() =>
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => E2E.Agree(Fill(32, 1), new byte[32]));

    [Fact]
    public void Base64Url_RoundTripsAndChecksLengths()
    {
        var d = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();
        var s = E2E.B64(d);
        Assert.DoesNotContain('+', s);
        Assert.DoesNotContain('/', s);
        Assert.DoesNotContain('=', s);
        Assert.Equal(d, E2E.FromB64(s));
        Assert.Null(E2E.FromB64(s, 299));
        Assert.Null(E2E.FromB64("***"));
    }

    [Fact]
    public void DataProtection_RoundTrips_AndRejectsTampering()
    {
        var dir = Directory.CreateTempSubdirectory("ab-dp-").FullName;
        try
        {
            var p = new PlatformDataProtection(dir);
            var secret = Encoding.UTF8.GetBytes("{\"credential\":\"abc\"}");
            var sealedData = p.Protect(secret);
            Assert.True(PlatformDataProtection.IsProtected(sealedData));
            Assert.DoesNotContain("credential", Encoding.UTF8.GetString(sealedData));
            Assert.Equal(secret, p.Unprotect(sealedData));
            sealedData[^1] ^= 1;
            Assert.Null(p.Unprotect(sealedData));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void LogScrubber_RemovesPathsUserNamesAndLinks()
    {
        var s = LogScrubber.Scrub($@"Could not open C:\Users\{Environment.UserName}\Downloads\secret plan.pdf; GET /dl/abcDEF123_- ; \\server\share\x.txt; /home/alice/a.txt");
        Assert.DoesNotContain("secret plan", s);
        Assert.DoesNotContain("abcDEF123", s);
        Assert.DoesNotContain("server", s);
        Assert.DoesNotContain("alice", s);
        if (Environment.UserName.Length >= 3) Assert.DoesNotContain(Environment.UserName, s, StringComparison.OrdinalIgnoreCase);
    }
}
