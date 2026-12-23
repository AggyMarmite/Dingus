#!/usr/bin/env bash
# Runs inside the emulator step: installs the debug APK, loads the test playlist, walks the guide, menu, player,
# settings and updater with the remote's keys, and checks the log for what should have happened.
set -u
OUT=${OUT:-out}; mkdir -p "$OUT"
APK=$1
PKG=app.dingus.tv
fail=0
shot() { adb exec-out screencap -p > "$OUT/$1.png"; }
key() { adb shell input keyevent "$1"; sleep "${2:-1}"; }
wait_log() { # wait_log <pattern> <seconds>
  for _ in $(seq 1 "$2"); do adb logcat -d -s DINGUS-TEST:I | grep -qE "$1" && return 0; sleep 1; done; return 1; }
check() { if wait_log "$1" "$2"; then echo "PASS $3"; echo "PASS $3" >> "$OUT/result.txt"; else echo "::error title=android self-test::$3"; echo "FAIL $3" >> "$OUT/result.txt"; [ "$fail" = 1 ] || diag "$3"; fail=1; fi; }
# On the first failure: which window has the remote's focus, and what Dingus's main thread is doing.
diag() {
  { echo "== first failure: $1"; adb shell dumpsys window | grep -E "mCurrentFocus|mFocusedApp|mInputMethodTarget"
    adb root >/dev/null 2>&1; sleep 2
    p=$(adb shell pidof $PKG | tr -d '\r'); echo "pid $p"
    adb shell kill -3 "$p"; sleep 3
    t=$(adb shell ls -t /data/anr 2>/dev/null | head -1 | tr -d '\r'); echo "trace $t"
    adb shell cat "/data/anr/$t" 2>/dev/null | sed -n '/"main"/,/^$/p' | head -60
  } >> "$OUT/diag.txt" 2>&1
}
fresh() { adb logcat -c; }
# Moves with KEY until the log shows PATTERN (e.g. the highlight reaching "focus navFilms"), up to MAX presses, rather
# than counting presses – so a new row, category or button somewhere doesn't throw the rest of the test off.
# press_until KEY PATTERN MAX [DELAY]. (Clears the log first, so only what happens now counts.)
# Only lines logged after it starts count (clearing the log first wasn't always done in time, so an old line could
# match and it'd stop a step short).
press_until() {
  local base; base=$(adb logcat -d -s DINGUS-TEST:I | wc -l)
  new() { adb logcat -d -s DINGUS-TEST:I | tail -n +$((base + 1)) | grep -qE "$1"; }
  for _ in $(seq 1 "$3"); do key "$1" "${4:-0.6}"; new "$2" && return 0; done
  sleep 2; new "$2"
}
# Quick mode: ONLY="xtream,home" runs just those sections (after the first playlist loads). Sections: backup, xtream,
# home, numbers, reminder, phone, vpn. Home and the films/shows checks need xtream (the login) before them.
section() { [ -z "${ONLY:-}" ] || [[ ",${ONLY// /}," == *",$1,"* ]]; }
# check_none <pattern> <what>: passes when nothing matching was logged since the last fresh.
check_none() { if adb logcat -d -s DINGUS-TEST:I | grep -qE "$1"; then echo "::error title=android self-test::$2"; echo "FAIL $2" >> "$OUT/result.txt"; adb logcat -d -s DINGUS-TEST:I | grep -E "$1" | head -5; fail=1; else echo "PASS $2"; echo "PASS $2" >> "$OUT/result.txt"; fi; }

adb install -r "$APK" || exit 1
fresh
adb logcat -s DINGUS-TEST:I AndroidRuntime:E > "$OUT/log-all.txt" &
adb shell am start -n $PKG/.MainActivity --es dingus_test_m3u http://10.0.2.2:8000/playlist.m3u
check "channels 3 categories 2" 60 "playlist loaded (3 channels, 2 categories)"
check "notice-done Playlist & TV guide updated" 60 "a note says when the playlist and guide have updated"
check "guide 3" 60 "guide read for all 3 channels"
sleep 3; shot 01-guide
# Things that only go wrong with particular names, lists or releases, checked inside the app.
adb shell am start -n $PKG/.MainActivity --es dingus_test_checks http://10.0.2.2:8000
check "selfcheck done" 30 "the quick checks ran"
for c in "titles" "specials last" "moving a category" "channel ids in an M3U link" "\+1 channels" "numbered \+ channels" "names that only look like backups" "guide times without seconds" "an expired subscription" "an update for another playlist" "showing a merged channel again" "the move code" "an update in an earlier release"; do check "selfcheck ok $c" 2 "quick check: ${c//\\/}"; done
adb logcat -d -s DINGUS-TEST:I | grep "selfcheck WRONG" | sed 's/^/::notice title=selfcheck::/'
if adb logcat -d -s DINGUS-TEST:I | grep -q "preview "; then
  echo "FAIL nothing plays until you choose a channel" >> "$OUT/result.txt"; fail=1
else echo "PASS nothing plays until you choose a channel" >> "$OUT/result.txt"; fi
key KEYCODE_DPAD_CENTER 1
check "preview Test 1 HD" 40 "OK plays the channel in the guide's window"
sleep 2; shot 01b-guide-playing

key KEYCODE_DPAD_RIGHT; key KEYCODE_DPAD_RIGHT; key KEYCODE_DPAD_DOWN 2; shot 02-guide-later
fresh
key KEYCODE_DPAD_CENTER 2; shot 02b-reminder-dialog
key KEYCODE_DPAD_CENTER 2
check "reminder-set true" 5 "OK on a later programme sets a reminder"
shot 02c-reminder-set
fresh
# LEFT until the categories open (how many it takes depends on where the guide's focus starts, so not a fixed three).
for _ in 1 2 3 4; do
  key KEYCODE_DPAD_LEFT 1
  adb logcat -d -s DINGUS-TEST:I | grep -q "categories-open" && break
done
sleep 1
check "categories-open" 5 "LEFT from what's on now shows the categories"
shot 03-categories
# Scrolling slowly through the categories (each one shows behind) mustn't jump back to "All channels".
fresh
press_until KEYCODE_DPAD_DOWN "category-focus .*Sport" 8 1.5; key KEYCODE_DPAD_CENTER 3   # to Sport
check "key KEYCODE_DPAD_CENTER on TextView/Sport" 5 "scrolling through categories keeps the highlight where you are"
key KEYCODE_DPAD_CENTER 3; shot 03b-sport
check "preview Test 3 Sport" 30 "picking a category shows its channels"
fresh
key KEYCODE_DPAD_LEFT 2; press_until KEYCODE_DPAD_UP "category-focus UK: Entertainment" 8 1.5; key KEYCODE_DPAD_CENTER 4   # back to UK: Entertainment
check "key KEYCODE_DPAD_CENTER on TextView/UK: Entertainment" 5 "moving up a category works too"
key KEYCODE_DPAD_CENTER 1
check "preview Test 1 HD" 30 "the guide shows that category's channels"
fresh
key KEYCODE_DPAD_DOWN 2
if adb logcat -d -s DINGUS-TEST:I | grep -q "preview Test 2"; then
  echo "FAIL moving down doesn't start the next channel by itself" >> "$OUT/result.txt"; fail=1
else echo "PASS moving down doesn't start the next channel by itself" >> "$OUT/result.txt"; fi
key KEYCODE_DPAD_CENTER 1
check "preview Test 2" 40 "OK plays it in the window (HLS)"
sleep 2; shot 04-category
fresh
key KEYCODE_DPAD_CENTER 2
check "fullscreen Test 2" 15 "OK again on the same channel grows it to full screen (same stream)"
sleep 3
if adb logcat -d -s DINGUS-TEST:I | grep -q "playing Test 2"; then
  echo "::error title=android self-test::the stream loaded again going full screen"; echo "FAIL full screen keeps the preview's stream (no second load)" >> "$OUT/result.txt"; fail=1
else echo "PASS full screen keeps the preview's stream (no second load)" >> "$OUT/result.txt"; fi
shot 04b-fullscreen
fresh
key KEYCODE_DPAD_UP
check "playing Test 1 HD" 45 "changing channel in full screen"
check "stats HD  ·  " 15 "full screen shows stream stats (HD, fps, Mbps)"
sleep 1; shot 05-player-info
fresh
key KEYCODE_DPAD_CENTER 1
check "info full" 5 "OK adds the times, progress and what's next"
shot 05a-player-info-full
# The mini guide: ▼ in full screen, over the picture; BACK closes it.
fresh
key KEYCODE_DPAD_DOWN 1.5
check "mini-guide open" 5 "DOWN in full screen opens the mini guide"
key KEYCODE_DPAD_DOWN 1; shot 05aa-mini-guide
key KEYCODE_BACK 1
check "mini-guide closed" 5 "BACK closes the mini guide"
sleep 12
fresh
key KEYCODE_DPAD_LEFT 0.3; key KEYCODE_DPAD_LEFT 2
check "timeshift behind (1[0-9]|2[0-9])s" 10 "LEFT rewinds live TV"
check "playing Test 1 HD" 20 "playback carries on from the earlier point"
sleep 2; shot 05b-rewound
key KEYCODE_MEDIA_PLAY_PAUSE 2
check "timeshift paused" 5 "play/pause pauses live TV"
shot 05c-paused
key KEYCODE_MEDIA_PLAY_PAUSE 1
key KEYCODE_MENU 2; shot 05d-options
key KEYCODE_DPAD_CENTER 2   # Add to Favourites
fresh
key KEYCODE_BACK; key KEYCODE_BACK 2
check "guide-shown Test 1 HD" 10 "BACK shrinks back to the guide, on the channel just watched"
sleep 2; shot 06-guide-after

fresh
key KEYCODE_BACK 1; key KEYCODE_DPAD_LEFT 2
check "menu-open" 5 "LEFT from the categories opens the main menu"
shot 06b-menu
press_until KEYCODE_DPAD_DOWN "focus settings\s*$" 9 0.5                              # down the menu to Settings
key KEYCODE_DPAD_CENTER 2
check "settings-shown" 10 "Settings opens from the menu"
shot 07-settings
key KEYCODE_DPAD_DOWN 1
check "settings-section TV guide" 5 "Settings: moving down the sections shows each one's options"
shot 07a-settings-guide
key KEYCODE_DPAD_DOWN 1
check "settings-section Live TV" 5 "Settings: Live TV comes after TV guide"
shot 07b-settings-live
fresh
press_until KEYCODE_DPAD_DOWN "settings-section Playback" 6 1; key KEYCODE_DPAD_RIGHT 1   # into Playback
check "settings-into Playback: Subtitles automatically" 3 "RIGHT from a section lands on its first option"
key KEYCODE_BACK 1; key KEYCODE_DPAD_UP 1
key KEYCODE_DPAD_RIGHT 1; key KEYCODE_DPAD_DOWN 1; shot 07c-settings-live-rows
key KEYCODE_BACK 1; key KEYCODE_BACK 2
# Settings → VPN: on/off, Quick Connect, Location and the IP address are right there.
fresh
adb shell am start -n $PKG/.MainActivity --es dingus_test_settings VPN
check "vpn-section" 10 "Settings → VPN shows the VPN's controls"
wait_log "vpn-ip" 20 >/dev/null && echo "note: $(adb logcat -d -s DINGUS-TEST:I | grep -o 'vpn-ip.*' | tail -1)" >> "$OUT/result.txt"
sleep 1; shot 07d-settings-vpn

fresh
adb shell am start -n $PKG/.MainActivity --es dingus_test_update_api http://10.0.2.2:8000/release.json
check "update-found 99.0.0" 30 "finds an update on the release page"
check "update-downloaded [0-9]+" 60 "downloads the update"
check "update-installer-opened|update-needs-permission" 15 "hands the update to Android's installer"
sleep 2; shot 08-update
key KEYCODE_BACK 2

# ---- Backup servers: the main server is down, so the playlist loads from the backup.
if section backup; then
fresh
adb shell am start -n $PKG/.MainActivity --es dingus_test_xtream_backup http://10.0.2.2:8000
check "server-in-use 1" 90 "Backup server: used when the main server is down"
check "channels 3 categories 2" 60 "Backup server: the playlist loads from it"
fi

# ---- An Xtream Codes login: films and TV shows.
if section xtream; then
fresh
adb shell am start -n $PKG/.MainActivity --es dingus_test_xtream http://10.0.2.2:8000
check "channels 3 categories 2" 60 "Xtream login: live channels loaded"
check "guide 3" 60 "Xtream login: guide read"
# The provider answers an update with an empty channel list: what was there stays, and the next update works.
curl -s "http://localhost:8000/control?empty=1" >/dev/null; fresh
adb shell am start -n $PKG/.MainActivity --ez dingus_test_refresh true
check "test-refresh failed channels 3 categories 2" 40 "an empty channel list doesn't replace the channels you have"
curl -s "http://localhost:8000/control?empty=0" >/dev/null; fresh
adb shell am start -n $PKG/.MainActivity --ez dingus_test_refresh true
check "test-refresh worked channels 3 categories 2" 40 "the next update works as usual"
# The provider can't be reached for a while (longer than the few quick tries): the channel comes back by itself.
adb shell am force-stop $PKG; sleep 1; fresh
adb shell am start -n $PKG/.MainActivity
check "guide-showing [1-9]" 30 "the guide shows straight away after a restart"
sleep 2; key KEYCODE_DPAD_CENTER 1
check "preview Test 1 HD" 40 "a channel plays from the Xtream login"
curl -s "http://localhost:8000/control?down=1" >/dev/null; fresh
check "waiting-for-connection" 150 "a channel waits while the provider can't be reached"
sleep 12; shot 08aa-waiting-connection
curl -s "http://localhost:8000/control?down=0" >/dev/null; fresh
check "connection-back after [1-9]" 40 "it notices when it's back"
check "(preview|playing) Test" 40 "and the channel starts again by itself"
sleep 3
fresh
key KEYCODE_DPAD_LEFT 2
check "categories-open" 5 "LEFT from what's on now opens the categories (even on a catch-up channel)"
key KEYCODE_DPAD_RIGHT 2
fresh
key KEYCODE_MENU 2; shot 08a-guide-menu; key KEYCODE_DPAD_CENTER 2                     # ≡ → Catch up…
check "catchup-list Test 1 HD [1-9]" 10 "≡ on a catch-up channel lists its past programmes"
shot 08b-catchup-guide
key KEYCODE_DPAD_CENTER 3
check "catchup Test 1 HD" 10 "picking one starts catch-up"
check "vod-playing" 40 "the catch-up programme plays"
check "account 0/2 online" 30 "the provider is asked for connections in use (server online)"
sleep 2; shot 08c-catchup-playing
key KEYCODE_BACK 3
fresh
key KEYCODE_BACK 1
check "categories-open" 5 "BACK shows the categories"
key KEYCODE_DPAD_LEFT 2
check "menu-open" 5 "then the main menu"
key KEYCODE_DPAD_DOWN 0.5                                # Films (under Live TV)
shot 09-menu-xtream
key KEYCODE_DPAD_CENTER 3
check "library movies 23" 40 "Films load"
sleep 3; shot 10-films
fresh
key KEYCODE_DPAD_RIGHT 1; key KEYCODE_DPAD_CENTER 3
check "details .* episodes 0" 30 "a film's details load"
sleep 2; shot 11-film-details
fresh
key KEYCODE_DPAD_CENTER 3
check "vod-playing" 40 "the film plays"
check "vod-details .* meta true plot true" 15 "the player's controls show the film's details and description"
for _ in 1 2 3 4 5; do key KEYCODE_DPAD_RIGHT 0.5; done
check "vod-skip 10" 5 "RIGHT on the progress bar skips 10 seconds"
sleep 3; check_none "vod-rebuffer" "skipping isn't taken for buffering"
sleep 0.5; shot 12-film-playing
sleep 6; fresh   # (the info gone by itself)
key KEYCODE_DPAD_CENTER 1
check_none "vod-pause" "OK with the info hidden only brings it up – the film carries on"
key KEYCODE_DPAD_CENTER 1
check "vod-pause" 5 "OK with the info up pauses"
sleep 6; check "pause-screen" 4 "a film paused for a few seconds shows the pause screen"; shot 12b-film-paused
key KEYCODE_DPAD_CENTER 1
check "vod-play" 5 "OK again plays"
fresh
key KEYCODE_BACK 3
check "detail-button .*Resume from" 10 "coming back offers to resume"
shot 13-film-resume
# The same for a film: the provider's down as it opens, then comes back.
curl -s "http://localhost:8000/control?down=1" >/dev/null; fresh
key KEYCODE_DPAD_CENTER 1
check "vod-waiting-for-connection" 90 "a film waits while the provider can't be reached"
sleep 3; shot 13a-film-waiting
curl -s "http://localhost:8000/control?down=0" >/dev/null; fresh
check "vod-connection-back after [1-9]" 40 "it notices when it's back"
check "vod-playing" 40 "and the film carries on by itself"
key KEYCODE_BACK 3
check "detail-button .*Resume from" 10 "BACK goes back to its page"
key KEYCODE_BACK 2; key KEYCODE_BACK 2
check "browse-panel shown" 5 "BACK from the films brings in their categories"
key KEYCODE_BACK 2
fresh
key KEYCODE_BACK 1; key KEYCODE_DPAD_LEFT 2
press_until KEYCODE_DPAD_DOWN "focus navShows" 6 0.5; key KEYCODE_DPAD_CENTER 3    # down the menu to TV Shows
check "library series 2" 40 "TV shows load"
sleep 2
fresh
key KEYCODE_DPAD_RIGHT 1; key KEYCODE_DPAD_CENTER 3
check "details .* episodes 4" 30 "a show's seasons and episodes load"
sleep 3; shot 14-show-details
# The first episode highlighted: nothing cut off on the left (then back up to Play).
press_until KEYCODE_DPAD_DOWN "focus episodeCard" 3 0.8; sleep 1; shot 14c-first-episode
fresh
for _ in 1 2 3; do key KEYCODE_DPAD_RIGHT 0.7; done
check_none "focus (play|restart|trailer|myList|watched)\b" "moving along the episodes stays on the episodes (never jumps up to the buttons)"
for _ in 1 2 3; do key KEYCODE_DPAD_LEFT 0.7; done
press_until KEYCODE_DPAD_UP "focus (play|restart|trailer|myList|watched)\b" 3 0.8
# (UP can land on a button further along: then LEFT along to Play – never LEFT from Play itself, which opens the menu.)
adb logcat -d -s DINGUS-TEST:I | grep "focus " | tail -1 | grep -qE "focus play\b" || press_until KEYCODE_DPAD_LEFT "focus play\b" 4 0.6
sleep 0.5
fresh
key KEYCODE_DPAD_CENTER 3
check "vod-playing" 40 "an episode plays"
key KEYCODE_DPAD_DOWN 1; press_until KEYCODE_DPAD_RIGHT "focus btnEpisodes" 5 0.5; shot 14a-player-buttons
# The screenshot can take long enough for the controls to hide: ▲ (brings them back onto the bar either way), ▼ to the
# first button, then across to Episodes – the same keys whether or not they'd hidden.
key KEYCODE_DPAD_UP 0.5; key KEYCODE_DPAD_DOWN 0.5; press_until KEYCODE_DPAD_RIGHT "focus btnEpisodes" 5 0.5
key KEYCODE_DPAD_CENTER 2
check "vod-episodes 4" 5 "Episodes in the player lists the show's episodes"
shot 14b-player-episodes
key KEYCODE_BACK 2; key KEYCODE_BACK 3
# A show opened before opens straight away next time, even after a restart (the saved copy, then checked).
adb shell am force-stop $PKG; sleep 1
fresh
adb shell am start -n $PKG/.MainActivity --es dingus_test_show 701
check "details-saved " 15 "a show opened before shows its details straight away after a restart"
check "details .* episodes 4" 30 "then checks them with the provider"
# The page is still the saved copy's: choosing its second episode plays that one (it played the first).
press_until KEYCODE_DPAD_DOWN "focus episodeCard" 3 0.8; key KEYCODE_DPAD_RIGHT 1; fresh; key KEYCODE_DPAD_CENTER 3
check "vod-playing .*S1 E2" 40 "the episode chosen is the one that plays"
key KEYCODE_BACK 3
key KEYCODE_BACK 2
fresh
adb shell am start -n $PKG/.MainActivity --es dingus_test_search test
check "search \"test\" [1-9]" 30 "search finds channels, films and shows"
sleep 2; shot 15-search
# OK on the search box (highlighted to start with) brings up the keyboard, and BACK always closes it again.
fresh
adb shell am start -n $PKG/.SearchActivity
sleep 3; key KEYCODE_DPAD_CENTER 2
check "search-typing" 10 "OK on the search box opens the keyboard"
shot 15a-search-keyboard
key KEYCODE_BACK 1.5
check "search-typing-done" 10 "BACK closes the keyboard"
shot 15b-search-keyboard-closed
# The side menu on Search: UP and DOWN move through it.
# (A fresh Search, with the box highlighted.)
# (Through the app: Android doesn't let a test open that screen directly.)
adb shell am start -n $PKG/.MainActivity --es dingus_test_search "''" >/dev/null; sleep 4; shot 15c-search-fresh
fresh
key KEYCODE_DPAD_LEFT 1.5
check "menu-open" 5 "LEFT on Search opens the side menu"
key KEYCODE_DPAD_UP 0.8
check "menu-row TV Shows" 5 "UP moves up the side menu on Search"
key KEYCODE_DPAD_DOWN 0.8; key KEYCODE_DPAD_DOWN 0.8
check "menu-row Settings" 5 "DOWN moves down the side menu on Search"
key KEYCODE_DPAD_RIGHT 1
fi

# ---- Home
if section home; then
fresh
adb shell am start -n $PKG/.HomeActivity
check "home rows [1-9]" 30 "Home shows its rows"
sleep 4; shot 16-home
fresh
key KEYCODE_DPAD_DOWN 3; shot 17-home-row2
check "row-land 1 title 0" 5 "DOWN from the top lands on the first title of the row (not the second)"
key KEYCODE_DPAD_DOWN 2
check "row-land 2 title 0" 5 "DOWN again lands on the first title of the next row"
key KEYCODE_DPAD_UP 2
fresh
key KEYCODE_DPAD_UP 1
check "home-focus row 0 heroWatch" 5 "UP from the rows goes back up to the top"
key KEYCODE_DPAD_LEFT 1.5
check "menu-open" 5 "LEFT at the left edge of Home opens the side menu"
shot 17b-home-menu
press_until KEYCODE_DPAD_DOWN "focus navFilms" 6 0.5; key KEYCODE_DPAD_CENTER 3     # down the menu to Films
check "library movies 23" 30 "Films opens from the side menu"
sleep 3; shot 18-films-rows
# Sitting still: no poster keeps being drawn again (that's what flickered).
sleep 2; fresh; sleep 4
check_none "card-binds [1-9]" "Films sitting still doesn't keep redrawing its posters"
# Along a row and back, down a row and back up: every move glides (no jumps), and the row doesn't keep re-laying out.
# (Down to Recently added first: the top row can be Continue watching with a single film, after the film test.)
fresh
key KEYCODE_DPAD_DOWN 1.2
for _ in 1 2 3 4 5 6; do key KEYCODE_DPAD_RIGHT 0.7; done
sleep 1; shot 18a-films-along
for _ in 1 2 3 4 5 6; do key KEYCODE_DPAD_LEFT 0.7; done
key KEYCODE_DPAD_UP 1.2; key KEYCODE_DPAD_DOWN 1.2
check_none "scroll-jump" "Films rows glide every way (along, back, down and up)"
key KEYCODE_DPAD_DOWN 3; shot 19-films-rows-2
fresh
key KEYCODE_DPAD_LEFT 1.5
check "browse-panel shown" 5 "LEFT from the first film brings in the categories panel"
shot 19-films-panel
press_until KEYCODE_DPAD_DOWN "browse-cat (Recently added|All films) [0-9]" 8 0.9   # down to a big category
check "browse-cat (Recently added|All films) [0-9]" 5 "moving through the categories shows each one"
press_until KEYCODE_DPAD_DOWN "browse-cat Drama" 6 0.9
check "browse-cat(-more)? Drama 21" 15 "a category's own list brings in the films filed under it as a second category"
press_until KEYCODE_DPAD_UP "browse-cat (Recently added|All films) [0-9]" 6 0.9   # back up to a big category for the grid checks
key KEYCODE_DPAD_RIGHT 1.5
check "browse-panel hidden" 5 "RIGHT goes into the films, the categories step aside"
shot 19-films-grid
key KEYCODE_DPAD_DOWN 0.8; key KEYCODE_DPAD_DOWN 0.8; key KEYCODE_DPAD_DOWN 1.5
check "grid-step 1[0-9]" 5 "DOWN steps down the grid a row at a time"
shot 19-films-grid-down
key KEYCODE_DPAD_UP 1.5
check "grid-step [5-9]" 5 "UP steps back up a row"
key KEYCODE_DPAD_LEFT 1.5
check "browse-panel shown" 5 "LEFT from the first column brings them back"
fresh
key KEYCODE_DPAD_DOWN 0.2; key KEYCODE_DPAD_RIGHT 1.5
check "browse-into grid" 5 "RIGHT straight after moving to another category goes into its titles"
shot 19b-films-category
key KEYCODE_DPAD_LEFT 1.5
check "browse-panel shown" 5 "…and LEFT goes back to the categories"
fresh
key KEYCODE_DPAD_LEFT 1.5
check "menu-open" 5 "the side menu opens on Films too"
shot 19a-films-menu
key KEYCODE_DPAD_RIGHT 1
check "menu-closed" 5 "RIGHT closes it"
fresh
key KEYCODE_BACK 2
check "home-shown" 10 "BACK from Films returns to Home"
key KEYCODE_DPAD_UP 0.5; key KEYCODE_DPAD_UP 0.5; key KEYCODE_DPAD_LEFT 1.5
press_until KEYCODE_DPAD_DOWN "focus settings\s*$" 8 0.4                               # down the menu to Settings
key KEYCODE_DPAD_CENTER 2
check "settings-shown" 10 "Settings opens from the side menu on Home"
# Settings → side menu → Live TV: the guide should be there straight away (not empty for a while).
fresh
key KEYCODE_DPAD_LEFT 1.5
press_until KEYCODE_DPAD_UP "focus navGuide" 8 0.4                                  # up the menu to Live TV
adb shell input keyevent KEYCODE_DPAD_CENTER; sleep 0.6; shot 19ab-live-from-settings-0s
sleep 1.5; shot 19ac-live-from-settings-2s
check "guide-(filled|showing) [1-9]" 10 "Live TV from Settings shows the channels"
key KEYCODE_BACK 1; key KEYCODE_BACK 1
adb shell am start -n $PKG/.HomeActivity
sleep 2
# Live TV from a freshly opened Home (the channels are already loaded by Home)
fresh
adb shell am force-stop $PKG
adb shell am start -n $PKG/.HomeActivity
check "home rows [1-9]" 30 "Home opens by itself"
check "home-from-saved [1-9]" 5 "…straight away, from what it showed last time"
check "home-loading-done" 30 "the loading screen gives way to Home"
fresh
adb shell am start -n $PKG/.HomeActivity --ez dingus_test_loading true
sleep 2; shot 16a-loading-screen
check "home-loading-gone" 15 "…and goes once Home's ready"
sleep 1
press_until KEYCODE_DPAD_LEFT "focus nav" 8 1.5; press_until KEYCODE_DPAD_DOWN "focus navGuide" 4 0.5; key KEYCODE_DPAD_CENTER 3     # menu → Live TV (LEFT does nothing until the loading screen has gone)
check "guide-filled [1-9]" 15 "Live TV from Home shows the channels"
check "guide-listings [1-9]" 15 "…with their listings, after Dingus was closed and opened again"
check "categories-open" 10 "…with the categories open first"
shot 19aa-live-from-home
adb shell am start -n $PKG/.HomeActivity --ez dingus_test_check true
sleep 15; shot 23-check-everything
key KEYCODE_BACK 2
# Move to another Fire TV: this one sends, and copies from itself (by address – as if found on the Wi-Fi).
fresh
adb shell am start -n $PKG/.MainActivity --ez dingus_test_move_send true
check "move-send code [0-9]{4} port [0-9]+" 10 "Move to another Fire TV shows a code and waits"
sleep 1; shot 24-move-send
mv_code=$(adb logcat -d -s DINGUS-TEST:I | grep -oE "move-send code [0-9]{4}" | tail -1 | awk '{print $3}')
# (The sending screen opens the copying one by itself in self-test builds, pointed at its own address.)
check "move-found" 10 "Copy from another Fire TV finds it"
sleep 1; key KEYCODE_DPAD_CENTER 1
for ch in $(echo "$mv_code" | grep -o .); do key KEYCODE_$ch 0.4; done
sleep 1; shot 24a-move-what
key KEYCODE_DPAD_CENTER 3
check "move-copied [0-9]+" 15 "…and copies the playlists, categories and settings across with the code"
check "move-sent" 10 "…and the sending one says it's been sent"
key KEYCODE_BACK 1; key KEYCODE_BACK 1
fi

# ---- Channel numbers off
if section numbers; then
fresh
adb shell am start -n $PKG/.MainActivity --ez dingus_test_numbers_off true
check "numbers false" 10 "channel numbers can be turned off"
sleep 3; shot 19b-guide-no-numbers
fi

# ---- A reminder coming up: the small card in the corner, BACK dismisses it
if section reminder; then
fresh
adb shell am start -n $PKG/.MainActivity --ez dingus_test_reminder true
check "reminder Reminder test" 15 "a reminder shows its card a minute before"
sleep 1; shot 19c-reminder-card
key KEYCODE_BACK 1.5
fi

# ---- Adding a playlist from a phone
if section phone; then
fresh
adb shell am start -n $PKG/.MainActivity --ez dingus_test_add_playlist true
check "phone-setup code" 15 "Add playlist: the phone page starts"
line=$(adb logcat -d -s DINGUS-TEST:I | grep -o "phone-setup code [0-9]* port [0-9]*" | tail -1)
PCODE=$(echo "$line" | awk '{print $3}'); PPORT=$(echo "$line" | awk '{print $5}')
sleep 1; shot 19c-add-playlist-phone
adb forward tcp:18766 tcp:$PPORT
curl -s -m 10 http://127.0.0.1:18766/ > "$OUT/phone-playlist-page.html"
curl -s -m 20 -X POST http://127.0.0.1:18766/save --data-urlencode "code=$PCODE" --data-urlencode "type=m3u" \
  --data-urlencode "name=Phone" --data-urlencode "m3u=http://10.0.2.2:8000/playlist.m3u" > "$OUT/phone-playlist-reply.html"
check "playlist-added Phone" 40 "Add playlist: one typed on a phone is checked and added"
sleep 2
fi

# ---- Built-in VPN (a real WireGuard server runs on the test machine)
if section vpn; then
if [ -n "${WG_CONF:-}" ] && [ -f "$WG_CONF" ]; then
  adb shell appops set $PKG ACTIVATE_VPN allow
  fresh
  adb shell am start -n $PKG/.MainActivity --ez dingus_test_vpn_phone true
  check "phone-setup code" 15 "VPN: the phone setup page starts"
  line=$(adb logcat -d -s DINGUS-TEST:I | grep -o "phone-setup code [0-9]* port [0-9]*" | tail -1)
  CODE=$(echo "$line" | awk '{print $3}'); PORT=$(echo "$line" | awk '{print $5}')
  sleep 1; shot 20-vpn-phone
  adb forward tcp:18765 tcp:$PORT
  curl -s -m 10 http://127.0.0.1:18765/ > "$OUT/phone-page.html"
  curl -s -m 10 -X POST http://127.0.0.1:18765/save --data-urlencode "code=$CODE" --data-urlencode "name=Test" --data-urlencode "conf@$WG_CONF" > "$OUT/phone-reply.html"
  check "vpn-imported Test" 10 "VPN: a config file sent from a phone is saved"
  sleep 1; key KEYCODE_BACK 2; shot 21-vpn-settings
  fresh
  adb shell am start -n $PKG/.MainActivity --es dingus_test_vpn_connect Test
  check "vpn on Test" 30 "VPN: connects"
  fresh
  adb shell am start -n $PKG/.MainActivity --es dingus_test_m3u http://10.66.0.1:8000/playlist.m3u
  check "channels 3 categories 2" 60 "VPN: the playlist loads through the tunnel"
  sleep 4; shot 22-guide-vpn
  fresh
  adb shell am start -n $PKG/.MainActivity --ez dingus_test_vpn_off true
  check "vpn off" 15 "VPN: disconnects"
  fresh
  adb shell am start -n $PKG/.MainActivity --ez dingus_test_vpn_quick true
  check "vpn on Test" 30 "VPN: Quick Connect connects"
  fresh
  adb shell am start -n $PKG/.MainActivity --ez dingus_test_vpn_off true
  check "vpn off" 15 "VPN: disconnects again"
  # The VPN server stops answering (its side taken down): Dingus notices it isn't carrying anything within a few
  # checks, stops saying connected, and reconnects by itself once the server's back.
  if sudo -n true 2>/dev/null; then
    fresh
    adb shell am start -n $PKG/.MainActivity --es dingus_test_m3u http://10.66.0.1:8000/playlist.m3u
    adb shell am start -n $PKG/.MainActivity --es dingus_test_vpn_connect Test
    if check "vpn on Test" 40 "VPN: connects with the playlist reachable through it"; then
      # (Settled first: its own check passing, so the server going away is what's tested – not a late connect.)
      fresh
      check "vpn-check ok" 30 "VPN: its traffic check passes while connected"
      sleep 1; fresh
      sudo ip link set wg0 down
      # (Noticed by its own check, or by the playlist not answering through it – either way it stops saying connected.)
      check "vpn-not-working|vpn connecting|vpn error" 45 "VPN: notices within seconds when nothing gets through, and stops saying connected"
      sleep 5; sudo ip link set wg0 up
      # (Back on by any route: its own reconnecting, or Find a location that works trying again.)
      check "vpn on Test|vpn-reconnected" 90 "VPN: reconnects by itself once the server answers again"
      adb logcat -d -s DINGUS-TEST:I | grep -E "vpn|streams|failover|server" | tail -60 | sed 's/^/  vpn-log: /' 
      adb shell am start -n $PKG/.MainActivity --ez dingus_test_vpn_off true
      check "vpn off" 15 "VPN: off after the reconnect"
    fi
    sudo ip link set wg0 up 2>/dev/null || true
  fi
  # A playlist that can't be reached through the VPN (nothing at that address in the tunnel): the location mustn't
  # count as connected.
  fresh
  adb shell am start -n $PKG/.MainActivity --es dingus_test_m3u http://10.66.0.9:8000/playlist.m3u
  sleep 3; fresh
  adb shell am start -n $PKG/.MainActivity --es dingus_test_vpn_connect Test
  check "vpn-no-playlist Test" 40 "VPN: a location your playlist can't be reached through isn't counted as connected"
  if adb logcat -d -s DINGUS-TEST:I | grep -q "vpn on Test"; then echo "FAIL VPN: said connected though the playlist wasn't reachable" | tee -a "$OUT/result.txt"; fail=1; fi
  adb shell am start -n $PKG/.MainActivity --ez dingus_test_vpn_off true
  check "vpn off" 15 "VPN: off again"
fi
fi

adb shell dumpsys gfxinfo $PKG | grep -E "Total frames rendered|Janky frames|90th percentile" | sed 's/^ */frames: /' | tee -a "$OUT/result.txt"
adb shell dumpsys meminfo $PKG | grep -E "TOTAL( PSS)?:" | head -1 | sed 's/^/memory: /' | tee -a "$OUT/result.txt"
adb logcat -d -s DINGUS-TEST:I AndroidRuntime:E > "$OUT/log.txt"
adb logcat -d -v brief '*:W' | grep -v "com.android.tv\|AsyncDvr" | tail -1500 > "$OUT/log-warnings.txt"
kill %1 2>/dev/null
if grep -A1 "FATAL EXCEPTION" "$OUT/log-all.txt" | grep -q "Process: $PKG"; then echo "::error title=android self-test::app crashed"; fail=1; fi
# Films: every category's own list was checked in the background (the whole list can leave films out).
if [ -n "${ONLY:-}" ]; then :  # (quick runs of other sections: the films check doesn't apply)
elif grep -q "vod-categories movies 3 had 23 added 0 failed 0" "$OUT/log-all.txt"; then echo "PASS every film category's own list is checked" >> "$OUT/result.txt"
else echo "::error title=android self-test::film categories not checked"; echo "FAIL every film category's own list is checked" >> "$OUT/result.txt"; grep "vod-categories" "$OUT/log-all.txt" | head -3 >> "$OUT/result.txt"; fail=1; fi
# Every highlight anywhere in the run, at its full lifted size: nothing cut off at an edge.
if grep -q "clip-risk" "$OUT/log-all.txt"; then echo "::error title=android self-test::a highlight is cut off"; echo "FAIL no highlight is cut off (clip-risk)" >> "$OUT/result.txt"; grep "clip-risk" "$OUT/log-all.txt" | sed 's/.*DINGUS-TEST: //' | sort | uniq -c | sort -rn | head -15 | tee -a "$OUT/result.txt"; fail=1
else echo "PASS no highlight is cut off" >> "$OUT/result.txt"; fi
[ $fail = 0 ] && echo PASSED >> "$OUT/result.txt" || echo FAILED >> "$OUT/result.txt"
exit $fail
