# Nonet User Guide

> For desktop version 0.4.1-beta.

## Import and play music

1. Open Playlists in the sidebar and select Liked Songs or create a playlist.
2. In the playlist toolbar, choose Add Music or Add Folder. You can also drop audio files into the playlist. Nonet references the original files, so keep them accessible.
3. Double-click a song to play it. Use the player bar to pause, skip, adjust volume, or seek. Drop an external file onto the player bar for temporary playback. Like it or add it to a playlist from More to keep it in your library.

## Find music and manage playlists

- Type in the top-right search box on Music and press Enter. Global searches local songs, playlists, artists and all enabled search providers. Open a matching playlist or artist above the songs. To limit the search, select Local or a platform beside the search box.
- Drag songs to reorder a playlist. Drag playlists in the sidebar to reorder them. A song’s More menu lets you view its details, add it to another playlist, or remove it from the current one.
- Use a playlist’s More menu to edit its name, description, or cover, and to import or export M3U. Use the toolbar’s batch actions to work with several songs at once.

## Play queue

Select the queue button next to Desktop Lyrics on the player bar. Select a track to play it, or drag tracks to change the order. Select the queue button again, click outside the panel, or press Esc to close it.

Use the playback mode button to switch between repeat list, repeat one, and shuffle. Shuffle creates a queue that plays in order. Choosing a song manually reshuffles the queue starting with that song.

To quit Nonet automatically, choose More → Sleep timer on the player bar. Enter at least one minute or choose hours and select Start timer. Reopen the dialog to see the remaining time, restart or cancel. The timer also works in the tray.

Gapless playback is on by default under Settings → Playback and lyrics. Tracks play continuously when the next one is ready and the sample rate and channel layout match. Silence in the recordings is preserved.

## Lyrics and Desktop Lyrics

- Click the cover on the player bar to open the lyrics page. Click it again to return. Scroll to preview a line and select the play button next to it to jump to that timestamp.
- Import a track with a matching .lrc beside it, or use More on the player bar to import LRC or TXT for the current track. Change the lyrics folder or timing offset in Settings.
- Select Desktop Lyrics to open a separate lyrics window. Hover over the lyrics to move, resize, or lock it. Use the unlock button on the player bar to regain control.

## Plugins and listening between devices

- In the Plugin Center, import an .impp file or enter a public GitHub Release link. Review the source and permissions, enable the plugin, and use its gear button to configure it. Plugins with pages appear in the sidebar. To change a subscribed playlist, edit it on the music platform and let Nonet sync it.
- Open the device listening page on both devices on the same local network. Enable sharing and copy an invitation on one device. Paste it on the other, then approve the connection on the device that issued it. Keep the device providing a track online during playback.

## Settings, listening statistics, and updates

- Choose a category in Settings or search for an option. Use the arrow beside Back to top to return. Change key bindings under General and shortcuts.
- In Appearance and layout, turn on Dynamic accent to follow the cover. Selecting background color extraction disables this mode. Turn both options off to pick a color manually. Use Layout to restore the default window size and center the window.
- Open listening statistics to see playback time. Select a day in the calendar to view the associated daily, monthly, and yearly totals.
- Back up or restore your library in Settings. If you move to another device, transfer the original audio files as well. The desktop app and standalone CLI use separate data folders.
- Open Settings → About to view the version and check for updates. Select New next to Nonet to download an update. If an older version cannot check, use the repository link in About to download from GitHub Releases.
- For keyboard commands and batch work, open Terminal in the sidebar and enter nonet help.
