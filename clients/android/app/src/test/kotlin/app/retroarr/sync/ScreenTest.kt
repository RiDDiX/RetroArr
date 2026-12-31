package app.retroarr.sync

import android.app.Activity
import android.app.job.JobScheduler
import android.content.ClipboardManager
import android.content.DialogInterface
import android.content.Intent
import android.content.res.Configuration
import android.graphics.Color
import android.net.NetworkCapabilities
import android.os.Looper
import android.view.KeyEvent
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.CheckBox
import android.widget.EditText
import android.widget.ListView
import android.widget.TextView
import app.retroarr.sync.run.SyncService
import app.retroarr.sync.store.PlatformFolder
import app.retroarr.sync.store.QueueStatus.INSTALLED
import app.retroarr.sync.store.RunState
import app.retroarr.sync.ui.Diagnosis
import app.retroarr.sync.ui.DiagnosisActivity
import app.retroarr.sync.ui.FoldersActivity
import app.retroarr.sync.ui.GameActivity
import app.retroarr.sync.ui.MainActivity
import app.retroarr.sync.ui.PairActivity
import app.retroarr.sync.ui.ReportActivity
import app.retroarr.sync.ui.ReviewActivity
import app.retroarr.sync.ui.SettingsActivity
import app.retroarr.sync.ui.Texts
import mockwebserver3.MockResponse
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.android.controller.ActivityController
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode
import org.robolectric.shadows.ShadowAlertDialog
import org.robolectric.shadows.ShadowToast
import java.io.File
import java.util.Locale
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/** The way of a user through the screens, on a handheld in landscape. */
@RunWith(RobolectricTestRunner::class)
@Config(qualifiers = "w640dp-h360dp-land-hdpi")
class ScreenTest {
    @get:Rule
    val device = TestDevice()

    private val controllers = mutableListOf<ActivityController<*>>()
    private val graph get() = device.graph

    private fun <T : Activity> open(screen: Class<T>, intent: Intent? = null): T {
        val controller = Robolectric.buildActivity(screen, intent).setup()
        controllers += controller
        return controller.get()
    }

    private fun close(activity: Activity) = controllers.single { it.get() === activity }.pause().stop().destroy()

    private fun Activity.next(): String? = shadowOf(this).nextStartedActivity?.component?.shortClassName?.substringAfterLast('.')

    private fun View.all(): Sequence<View> = sequence {
        if (visibility != View.VISIBLE) return@sequence
        yield(this@all)
        if (this@all is ViewGroup) for (i in 0 until childCount) yieldAll(getChildAt(i).all())
    }

    private val Activity.views get() = findViewById<View>(R.id.root).all()
    private val Activity.words get() = views.filterIsInstance<TextView>().map { it.text.toString() }.toList()
    private fun Activity.has(text: String) = words.any { text in it }

    private fun await(what: String, condition: () -> Boolean) {
        val end = System.nanoTime() + TimeUnit.SECONDS.toNanos(15)
        while (!condition()) {
            assertTrue("$what is missing", System.nanoTime() < end)
            shadowOf(Looper.getMainLooper()).idle()
            Thread.sleep(5)
        }
    }

    private fun Activity.await(text: String) = await("\"$text\" in $words") { has(text) }

    private fun Activity.press(text: String) {
        await(text)
        // A row is clicked as a whole.
        val label = views.filterIsInstance<TextView>().first { it.text.toString() == text }
        assertTrue(generateSequence<View>(label) { it.parent as? View }.first { it.isClickable }.performClick())
    }

    private fun addGames() {
        device.server.games += TestGame(1, "Pokémon", "gb", TestFile("Pokemon.gb", content("pokemon")))
        device.server.games += TestGame(2, "Racer", "psx", TestFile("Racer.bin", content("racer")), TestFile("Racer.cue", content("cue")))
        device.server.games += TestGame(
            3, "Broken", "psx", state = "incomplete", problems = listOf("missing_file" to "Track 2 is missing"),
        )
        device.server.games += TestGame(
            4, "Cabinet", "arcade", TestFile("cabinet.zip", content("zip")),
            problems = listOf("arcade_set" to "It may need more files"),
        )
    }

    private val MainActivity.list get() = findViewById<ListView>(R.id.list)
    private val MainActivity.primary get() = findViewById<Button>(R.id.primary)

    private fun MainActivity.rows() = (0 until list.adapter.count).map { list.adapter.getView(it, null, list) }
        .map { row -> row.all().filterIsInstance<TextView>().filter { it !is CheckBox }.map { it.text.toString() }.toList() }

    private fun MainActivity.click(title: String) {
        val position = rows().indexOfFirst { it.first() == title }
        assertTrue(list.performItemClick(list.adapter.getView(position, null, list), position, 0))
    }

    @Test
    fun `from the first start to the pairing`() {
        graph.library.disconnect()
        val main = open(MainActivity::class.java)
        main.await("Not paired")
        main.press("Pair with RetroArr")
        assertEquals("PairActivity", main.next())

        val pair = open(PairActivity::class.java)
        val (address, code) = pair.views.filterIsInstance<EditText>().toList()
        assertEquals("https://", address.text.toString())
        address.setText("http://localhost:${device.server.port}/retro")
        code.setText(device.server.code)
        pair.press("Connect")
        pair.await("only connects over https://")

        address.setText(device.server.address + "/")
        code.setText("AAAA-BBBB")
        pair.press("Connect")
        pair.await("The code is wrong")

        graph.settings.baseTree = null
        code.setText(" k7qf m2xp ")
        pair.press("Connect")
        await("the end") { pair.isFinishing }
        assertEquals("FoldersActivity", pair.next())
        assertEquals(device.server.address, graph.settings.server)
    }

    @Test
    fun `the folders come with suggestions the user can change`() {
        addGames()
        File(device.roms, "PSX").mkdir()
        graph.settings.baseTree = null
        // The catalog was not read yet, so the screen does that.
        val folders = open(FoldersActivity::class.java)
        folders.await("PSX")
        folders.press("Base folder")
        val request = shadowOf(folders).nextStartedActivityForResult
        assertEquals(Intent.ACTION_OPEN_DOCUMENT_TREE, request.intent.action)

        val tree = TestStorage.pick(device.context, "ROMs")
        val flags = Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION
        device.context.contentResolver.releasePersistableUriPermission(tree, flags)
        shadowOf(folders).receiveResult(request.intent, Activity.RESULT_OK, Intent().setData(tree).addFlags(flags))
        folders.await("ROMs/PSX")
        folders.await("ROMs/gb (new)")
        assertEquals(tree, device.context.contentResolver.persistedUriPermissions.single().uri)
        folders.press("Done")
        await("the end") { folders.isFinishing }
        assertEquals(mapOf("psx" to "PSX", "gb" to "gb", "arcade" to "arcade"), graph.platformFolders.all().mapValues { it.value.subfolder })
    }

    @Test
    fun `choose, look at the plan and sync`() {
        addGames()
        val main = open(MainActivity::class.java)
        await("the games") { main.list.adapter.count > 0 }
        val rows = main.rows().map { it.take(2) }
        assertEquals(
            listOf(
                listOf("ARCADE"), listOf("Cabinet", "Not on this device"),
                listOf("GB"), listOf("Pokémon", "Not on this device"),
                listOf("PSX"), listOf("Broken", "Can't be downloaded: Track 2 is missing"), listOf("Racer", "Not on this device"),
            ),
            rows,
        )
        assertFalse(main.primary.isEnabled)
        main.click("Racer")
        main.click("Pokémon")
        main.click("Racer")
        main.await("Chosen: 1 game, ")
        assertTrue(main.primary.isEnabled)
        main.press("Sync now")
        assertEquals("ReviewActivity", main.next())

        val review = open(ReviewActivity::class.java)
        review.await("To download: ")
        review.await("ROMs/gb (new)")
        review.await("Wi-Fi or Ethernet only")
        review.await("Android doesn't tell")
        review.press("Start sync")
        // Android 13 asks once whether the app may show notifications.
        assertEquals(1, shadowOf(review).lastRequestedPermission.requestedPermissions.size)
        review.onRequestPermissionsResult(1, arrayOf(), intArrayOf())
        await("the end") { review.isFinishing }
        assertEquals(RunState.SCHEDULED, graph.control.state)

        Robolectric.buildService(SyncService::class.java).create().startCommand(0, 1)
        main.await("Sync finished.")
        main.await("1 installed")
        await("the state") { main.rows().any { it.take(2) == listOf("Pokémon", "On this device") } }
        assertEquals(setOf("gb/Pokemon.gb"), device.files().keys)

        val report = open(ReportActivity::class.java)
        report.await("Rescan ROM directory")
        report.await("Pokémon")
    }

    @Test
    fun `search, platform and all of what is shown`() {
        addGames()
        val main = open(MainActivity::class.java)
        await("the games") { main.list.adapter.count > 0 }
        main.findViewById<EditText>(R.id.search).setText("pokemon")
        assertEquals(listOf("GB", "Pokémon"), main.rows().map { it.first() })
        main.press("Choose all")
        main.await("Choose none")
        main.await("Chosen: 1 game")
        main.findViewById<EditText>(R.id.search).setText("")
        main.press("Choose all")
        // The broken one can't be chosen.
        main.await("Chosen: 3 games")
        main.press("Choose none")
        main.await("Chosen: 0 games")
        main.findViewById<EditText>(R.id.search).setText("nothing like this")
        main.await("No game matches.")
    }

    @Test
    fun `a gamepad opens the details`() {
        addGames()
        val main = open(MainActivity::class.java)
        await("the games") { main.list.adapter.count > 0 }
        main.list.requestFocusFromTouch()
        main.list.setSelection(3)
        shadowOf(Looper.getMainLooper()).idle()
        main.list.dispatchKeyEvent(KeyEvent(KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_DPAD_RIGHT))
        val intent = shadowOf(main).nextStartedActivity
        assertEquals("1-main", intent.getStringExtra(GameActivity.SET_ID))
    }

    @Test
    fun `details show files, hints and actions`() {
        addGames()
        device.sync("Racer")
        device.put("psx/Racer.cue", content("changed by hand", 500))
        fun details(setId: String) = open(GameActivity::class.java, Intent().putExtra(GameActivity.SET_ID, setId))

        val broken = details("3-main")
        broken.await("Track 2 is missing")
        assertFalse(broken.has("Sync this game"))

        val cabinet = details("4-main")
        cabinet.await("It may need more files")
        cabinet.await("arcade/cabinet.zip")

        val racer = details("2-main")
        racer.await("On this device, not compared yet")
        racer.press("Check files")
        racer.await("Changed on this device")
        racer.press("Replace the files at the next sync")
        await("the consent") { graph.queue.confirmation("2-main") != null }
        close(racer)
        assertEquals(INSTALLED, device.sync("Racer")["Racer"]!!.status)
    }

    @Test
    fun `a withdrawn access leads to pairing`() {
        addGames()
        device.refresh()
        device.server.revoked = true
        val main = open(MainActivity::class.java)
        main.await("RetroArr has withdrawn the access")
        main.press("Refresh")
        main.press("Pair with RetroArr")
        assertEquals("PairActivity", main.next())
        assertEquals(4, graph.library.view().games.size)
    }

    @Test
    fun `settings switch BIOS, clear and disconnect`() {
        val settings = open(SettingsActivity::class.java)
        settings.press("BIOS files")
        assertTrue(graph.settings.syncBios)
        assertEquals("FoldersActivity", settings.next())
        settings.press("Use any network")
        assertTrue(graph.settings.anyNetwork)

        val folder = graph.volumes.all().first().staging.also { it.mkdirs() }
        File(folder, "${"0".repeat(64)}.part").writeBytes(ByteArray(5_000_000))
        val again = open(SettingsActivity::class.java)
        again.await("5.0 MB")
        again.press("Temporary files")
        val warning = ShadowAlertDialog.getLatestAlertDialog()
        assertTrue("Unfinished downloads" in shadowOf(warning).message.toString())
        warning.getButton(DialogInterface.BUTTON_POSITIVE).performClick()
        again.await("0 B")

        again.press("Disconnect")
        val question = ShadowAlertDialog.getLatestAlertDialog()
        assertTrue("Settings → Devices" in shadowOf(question).message.toString())
        question.getButton(DialogInterface.BUTTON_POSITIVE).performClick()
        again.await("Pair with RetroArr")
        assertNull(graph.settings.server)
        assertNull(graph.tokens.load(device.server.address))
    }

    @Test
    fun `the diagnosis has no secrets`() {
        addGames()
        device.server.intercept = { request ->
            if ("cabinet" in request.target || request.target.endsWith(device.server.games[3].fileId(device.server.games[3].files[0]))) {
                MockResponse.Builder().code(302).addHeader("Location", "https://login.private.example/").build()
            } else {
                null
            }
        }
        device.put("psx/Racer.cue", content("foreign", 10))
        device.sync()
        assertEquals(Problem.REDIRECT, graph.settings.runProblem)
        val text = Diagnosis(device.context, graph).text()
        for (secret in listOf(
            device.server.token, device.server.code, "localhost", device.server.port.toString(), "private.example", "content:",
            "ROMs", TestStorage.ROOT, "Racer", "Pok", "Cabinet", "Test handheld", "Offline", "/retro",
        )) assertFalse("$secret in\n$text", secret in text)
        for (fact in listOf("API 33", "REDIRECT", "Base folder: ${TestStorage.AUTHORITY}", "permission: yes", "free unknown", "CONFLICT 1")) {
            assertTrue("$fact not in\n$text", fact in text)
        }
        val screen = open(DiagnosisActivity::class.java)
        screen.press("Copy")
        val clipboard = device.context.getSystemService(ClipboardManager::class.java)
        assertTrue(clipboard.primaryClip!!.getItemAt(0).text.startsWith("RetroArr Sync ${BuildConfig.VERSION_NAME}"))
    }

    @Test
    fun `the storage test adds its result to the diagnosis and gives way to a sync`() {
        val screen = open(DiagnosisActivity::class.java)
        graph.settings.setRun(RunState.SCHEDULED)
        graph.control.start()
        screen.press("Test storage")
        assertEquals("Not while a sync is running or waiting.", ShadowToast.getTextOfLatestToast())
        graph.control.cancel()

        screen.press("Test storage")
        screen.await("Storage test")
        screen.press("Copy")
        val text = device.context.getSystemService(ClipboardManager::class.java).primaryClip!!.getItemAt(0).text
        assertTrue("$text", Regex("  Base folder \\(unknown\\): 8 KiB: [\\d.]+ MB/s, .*4096 KiB: [\\d.]+ MB/s\n  App folder").containsMatchIn(text))

        screen.press("Test storage")
        close(screen)
        // The worker is free again at once.
        graph.control.alone { assertEquals(emptyList<File>(), device.staged()) }
    }

    @Test
    @Config(qualifiers = "+de")
    fun `every problem has its words, also in German`() {
        val german = Texts(device.context)
        val english = Texts(device.context.createConfigurationContext(Configuration().apply { setLocale(Locale.ENGLISH) }))
        for (problem in Problem.entries) {
            val text = german.problem(problem, "file\nother")
            assertTrue("$problem: $text", text.length > 10 && "%" !in text)
            assertNotEquals(text, english.problem(problem, "file\nother"))
        }
        open(MainActivity::class.java).await("Diesem Gerät sind keine Spiele zugeordnet")
    }

    @Test
    @Config(sdk = [36])
    fun `allowing any network reaches a sync that waits`() {
        addGames()
        device.refresh()
        device.choose()
        val jobs = device.context.getSystemService(JobScheduler::class.java)
        graph.control.start()
        fun needsWifi() = jobs.allPendingJobs.single().requiredNetwork!!.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
        assertTrue(needsWifi())
        val settings = open(SettingsActivity::class.java)
        settings.press("Use any network")
        assertFalse(needsWifi())
        settings.press("Use any network")
        assertTrue(needsWifi())
    }

    @Test
    fun `temporary files stay when a run has begun meanwhile`() {
        addGames()
        device.refresh()
        device.choose()
        val part = File(graph.volumes.all().first().staging.also { it.mkdirs() }, "${"0".repeat(64)}.part")
        part.writeBytes(ByteArray(5_000))
        val settings = open(SettingsActivity::class.java)
        settings.press("Temporary files")
        val gate = CountDownLatch(1)
        device.server.intercept = { gate.await(20, TimeUnit.SECONDS); null }
        val run = graph.control.run {}
        ShadowAlertDialog.getLatestAlertDialog().getButton(DialogInterface.BUTTON_POSITIVE).performClick()
        // This one reads the size after anything the button has started.
        open(SettingsActivity::class.java).await("Temporary files")
        assertTrue(part.exists())
        run.stop(StopSignal.Reason.CANCELLED)
        gate.countDown()
        await("the end") { graph.control.state != RunState.RUNNING }
    }

    @Test
    fun `asks for checksums one at a time`() {
        device.server.games += TestGame(1, "Slow", "gb", TestFile("Slow.gb", content("slow")), state = "hashing")
        device.refresh()
        device.choose()
        val main = open(MainActivity::class.java)
        await("the games") { main.list.adapter.count > 0 }
        val gate = CountDownLatch(1)
        fun asked() = device.server.requests.count { "gameIds" in it.target }
        device.server.intercept = { if ("gameIds" in it.target) gate.await(20, TimeUnit.SECONDS); null }
        repeat(20) { shadowOf(Looper.getMainLooper()).idleFor(5, TimeUnit.SECONDS) }
        close(main)
        gate.countDown()
        // Anything else that waited in line would come before this.
        open(MainActivity::class.java).press("Refresh")
        val before = device.server.requests.size
        await("the refresh") { device.server.requests.size > before && device.server.requests.last().target.contains("limit") }
        assertEquals(1, asked())
    }

    @Test
    fun `an installed game the server can't offer is still shown as installed`() {
        addGames()
        device.sync("Pokémon")
        val pokemon = device.server.games[0]
        val files = pokemon.files
        pokemon.state = "missing"
        pokemon.files = emptyList()
        device.refresh()
        val texts = Texts(device.context)
        assertEquals("On this device · Can't be downloaded", texts.state(device.game("Pokémon")))
        val details = open(GameActivity::class.java, GameActivity.intent(device.context, device.game("Pokémon")))
        details.await("gb/Pokemon.gb")

        File(device.roms, "gb/" + files[0].path).delete()
        assertEquals("Can't be downloaded", texts.state(device.game("Pokémon")))
    }

    @Test
    fun `turning the screen does not lose the pairing`() {
        graph.library.disconnect()
        graph.settings.baseTree = null
        val controller = Robolectric.buildActivity(PairActivity::class.java).setup()
        val pair = controller.get()
        val (address, code) = pair.views.filterIsInstance<EditText>().toList()
        address.setText(device.server.address)
        code.setText(device.server.code)
        val gate = CountDownLatch(1)
        device.server.intercept = { gate.await(20, TimeUnit.SECONDS); null }
        pair.press("Connect")
        controller.configurationChange(
            Configuration(pair.resources.configuration).apply {
                orientation = Configuration.ORIENTATION_PORTRAIT
                screenWidthDp = 360
                screenHeightDp = 640
            },
        )
        gate.countDown()
        await("the pairing") { graph.settings.server != null }
        await("the end") { controller.get().isFinishing }
        assertEquals("FoldersActivity", controller.get().next())
    }

    @Test
    fun `an early answer about notifications starts nothing`() {
        addGames()
        device.refresh()
        device.choose("Racer")
        val controller = Robolectric.buildActivity(ReviewActivity::class.java).create().start()
        controllers += controller
        val review = controller.get()
        review.onRequestPermissionsResult(1, arrayOf(), intArrayOf())
        controller.resume().visible()
        review.await("Start sync")
        // This one gets its answer after anything the review has started.
        open(SettingsActivity::class.java).await("Temporary files")
        assertFalse(review.isFinishing)
        assertEquals(listOf("Racer"), graph.queue.entries().map { it.title })
        assertEquals(RunState.NONE, graph.control.state)
    }

    @Test
    fun `details of a game from an earlier server`() {
        device.server.games += TestGame(12, "Old Quest", "gb", TestFile("Quest.gb", content("quest")))
        device.sync()
        TestServer().use { other ->
            other.games += TestGame(12, "New Race", "gb", TestFile("Race.gb", content("race")))
            graph.library.pair(other.address, other.code)
            device.refresh()
            for (game in device.view().games) {
                val details = open(GameActivity::class.java, GameActivity.intent(device.context, game))
                details.await(game.title)
                details.await(if (game.set == null) "gb/Quest.gb" else "gb/Race.gb")
            }
        }
    }

    @Test
    fun `a card that is out makes one text for all its games`() {
        for (id in 1L..50L) device.server.games += TestGame(id, "Game $id", "gb", TestFile("$id.gb", content("$id", 10)))
        device.refresh()
        device.choose()
        device.card.gone = true
        val review = open(ReviewActivity::class.java)
        // It leads to the folders first, and stays when the user comes back.
        await("the folders") { review.next() == "FoldersActivity" }
        controllers.single { it.get() === review }.pause().stop().start().resume()
        await("the review") { review.words.any { "Game 50" in it } }
        assertTrue("${review.words.size}", review.words.size < 20)
    }

    @Test
    fun `a second folder can be picked, but not the base folder again`() {
        addGames()
        device.refresh()
        File(device.roms.parentFile, "Games/PSX").mkdirs()
        val folders = open(FoldersActivity::class.java)
        folders.await("Not used.")
        val flags = Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION
        fun pick(name: String) {
            folders.press("Second folder")
            val request = shadowOf(folders).nextStartedActivityForResult.intent
            val tree = TestStorage.pick(device.context, name)
            shadowOf(folders).receiveResult(request, Activity.RESULT_OK, Intent().setData(tree).addFlags(flags))
        }
        pick("ROMs")
        assertEquals(null, graph.settings.secondTree)
        pick("Games")
        folders.await("ROMs/gb (new)\nGames/gb (new)")
        // The folder PSX is there, whatever its case.
        assertTrue(folders.words.any { it.endsWith("\nGames/psx") })
        assertEquals("ROMs", graph.settings.baseTree!!.lastPathSegment!!.substringAfter(':'))
    }

    @Test
    fun `a folder that is gone holds up only its own games`() {
        addGames()
        device.put("PS/other.txt", content("other"))
        graph.platformFolders.set("psx", PlatformFolder(TestStorage.pick(device.context, "ROMs/PS"), ""))
        graph.settings.baseTree = TestStorage.pick(device.context, "Elsewhere")
        graph.settings.askedForNotifications = true
        device.refresh()
        device.choose("Racer", "Pokémon")
        graph.queue.fill(emptyList())
        val review = open(ReviewActivity::class.java)
        review.press("Start sync")
        await("the end") { review.isFinishing }
        val results = device.run()
        assertEquals(INSTALLED, results["Racer"]!!.status)
        assertEquals(Problem.FOLDER_GONE, results["Pokémon"]!!.problem)
    }

    @Test
    fun `a start the database refuses says so`() {
        addGames()
        graph.settings.askedForNotifications = true
        device.refresh()
        device.choose("Racer")
        graph.database.change("CREATE TRIGGER refuse BEFORE INSERT ON queue BEGIN SELECT RAISE(ABORT, 'refused'); END")
        val review = open(ReviewActivity::class.java)
        review.press("Start sync")
        await("the message") { ShadowToast.getTextOfLatestToast() != null }
        assertEquals(Texts(device.context).problem(Problem.STORAGE_REFUSED, null), ShadowToast.getTextOfLatestToast())
        assertFalse(review.isFinishing)
    }

    @Test
    fun `a page that can't be read stops waiting`() {
        graph.database.change("DROP TABLE queue")
        val review = open(ReviewActivity::class.java)
        await("the message") { ShadowToast.getTextOfLatestToast() != null }
        assertEquals(View.GONE, review.findViewById<View>(R.id.busy).visibility)
    }

    @Test
    fun `turning the screen reads the catalog once`() {
        addGames()
        val gate = CountDownLatch(1)
        device.server.intercept = { gate.await(20, TimeUnit.SECONDS); null }
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup()
        controllers += controller
        repeat(3) { controller.recreate() }
        gate.countDown()
        val main = controller.get()
        await("the games") { main.list.adapter.count > 0 }
        await("the end") { !main.has("Reading") }
        assertEquals(1, device.server.requests.count { "limit=" in it.target })
        main.findViewById<View>(R.id.refresh).performClick()
        await("a second read") { device.server.requests.count { "limit=" in it.target } == 2 }
    }

    @Test
    fun `the main screen learns of a pairing whose screen was left`() {
        addGames()
        graph.library.disconnect()
        val pair = open(PairActivity::class.java)
        val (address, code) = pair.views.filterIsInstance<EditText>().toList()
        address.setText(device.server.address)
        code.setText(device.server.code)
        val gate = CountDownLatch(1)
        device.server.intercept = { gate.await(20, TimeUnit.SECONDS); null }
        pair.press("Connect")
        close(pair)
        val main = open(MainActivity::class.java)
        main.await("Pair with RetroArr")
        gate.countDown()
        main.await("Test handheld")
        await("the games") { main.list.adapter.count > 0 }
        assertFalse(main.has("Not paired"))
    }

    private fun assertListAndButtonsHaveRoom() {
        addGames()
        device.refresh()
        device.choose()
        graph.settings.catalogProblem = Problem.CERTIFICATE_UNTRUSTED
        graph.settings.setRun(RunState.INTERRUPTED, Problem.UNREACHABLE)
        device.connect(null)
        val main = open(MainActivity::class.java)
        await("the games") { main.list.adapter.count > 0 }
        shadowOf(Looper.getMainLooper()).idle()
        val dp = main.resources.displayMetrics.density
        assertTrue("list ${main.list.height / dp} dp", main.list.height >= 72 * dp)
        for (id in listOf(R.id.primary, R.id.settings)) {
            val height = main.findViewById<View>(id).height
            assertTrue("button ${height / dp} dp", height >= 48 * dp)
        }
    }

    @Test
    @Config(qualifiers = "w360dp-h360dp-port-xhdpi")
    @GraphicsMode(GraphicsMode.Mode.NATIVE)
    fun `a square screen has room for list and buttons after an error`() = assertListAndButtonsHaveRoom()

    @Test
    @Config(qualifiers = "w360dp-h640dp-port-xhdpi", fontScale = 2f)
    @GraphicsMode(GraphicsMode.Mode.NATIVE)
    fun `large letters leave room for list and buttons after an error`() = assertListAndButtonsHaveRoom()

    @Test
    @Config(qualifiers = "w312dp-h616dp-port-hdpi", fontScale = 1.3f)
    @GraphicsMode(GraphicsMode.Mode.NATIVE)
    fun `large letters leave room for the search`() = assertSearchHasRoom()

    @Test
    @Config(qualifiers = "w640dp-h360dp-land-hdpi", fontScale = 2f)
    @GraphicsMode(GraphicsMode.Mode.NATIVE)
    fun `large letters leave room for the search in landscape`() = assertSearchHasRoom()

    @Test
    @Config(qualifiers = "w360dp-h640dp-port-xhdpi")
    @GraphicsMode(GraphicsMode.Mode.NATIVE)
    fun `the keyboard leaves room for what the search finds`() {
        addGames()
        device.refresh()
        val main = open(MainActivity::class.java)
        await("the games") { main.list.adapter.count > 0 }
        val dp = main.resources.displayMetrics.density
        main.findViewById<View>(R.id.root).setPadding(0, (24 * dp).toInt(), 0, (280 * dp).toInt())
        shadowOf(Looper.getMainLooper()).idle()
        assertTrue("list ${main.list.height / dp} dp", main.list.height >= 72 * dp)
    }

    private fun assertSearchHasRoom() {
        addGames()
        device.refresh()
        val main = open(MainActivity::class.java)
        await("the games") { main.list.adapter.count > 0 }
        shadowOf(Looper.getMainLooper()).idle()
        val width = main.findViewById<View>(R.id.search).width / main.resources.displayMetrics.density
        assertTrue("search $width dp", width >= 120)
    }

    @Test
    fun `the light buttons of the navigation bar are on a dark one`() {
        val window = open(MainActivity::class.java).window
        assertTrue(Color.luminance(window.navigationBarColor) < 0.2)
    }

    @Test
    fun `many games to replace don't get a row each`() {
        for (id in 1L..60L) device.server.games += TestGame(id, "Game $id", "gb", TestFile("$id.gb", content("$id", 10)))
        device.sync()
        for (id in 1..60) device.server.games[id - 1].files = listOf(TestFile("$id.gb", content("new $id", 10)))
        device.refresh()
        val review = open(ReviewActivity::class.java)
        review.await("Not listed here: 10 games")
        assertEquals(50, review.views.filterIsInstance<CheckBox>().count())
    }
}
