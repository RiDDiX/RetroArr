package app.retroarr.sync

import app.retroarr.sync.net.ServerAddress
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class ServerAddressTest {
    private fun problem(text: String) = assertThrows(SyncException::class.java) { ServerAddress.parse(text) }.problem

    @Test
    fun `accepts host, port and base path`() {
        assertEquals("https://retroarr.example", ServerAddress.parse(" https://RetroArr.example/ ").base)
        assertEquals("https://nas:2728/retro/arr", ServerAddress.parse("HTTPS://nas:2728/retro/arr//").base)
        assertEquals("https://192.168.1.5:8443", ServerAddress.parse("https://192.168.1.5:8443").base)
        assertEquals("https://[fd00::1]:8443", ServerAddress.parse("https://[fd00::1]:8443/").base)
        assertEquals("https://xn--mller-kva.example", ServerAddress.parse("https://müller.example:443").base)
        assertEquals(
            "https://nas/retro/api/v3/sync/v1/manifest?limit=200",
            ServerAddress.parse("https://nas/retro").endpoint("manifest?limit=200").toString(),
        )
    }

    @Test
    fun `refuses http with its own message`() {
        assertEquals(Problem.ADDRESS_NOT_HTTPS, problem("http://nas:2727"))
    }

    @Test
    fun `refuses everything that is not a plain https address`() {
        for (text in listOf(
            "", "nas", "ftp://nas", "https://", "https:///path", "https://user@nas", "https://user:pw@nas", "https://nas?x=1",
            "https://nas/#top", "https://nas/a?b", "https://nas/../x", "https://nas/a//b", "https://nas:0", "https://nas:99999",
            "https://nas:12ab", "https://na s", "https://nas\\@evil", "https://nas/a b", "https://fd00::1",
        )) {
            assertEquals(text, Problem.ADDRESS_INVALID, problem(text))
        }
    }
}
