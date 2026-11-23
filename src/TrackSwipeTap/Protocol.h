#pragma once
// Shared between TrackSwipe (src/TrackSwipe/Interop/TaskbarTap.cs mirrors these values) and TrackSwipeTap.dll.
#include <windows.h>

namespace TrackSwipeTap
{
    // {5C36979C-4B69-4AE1-9B76-9D4B249E5659}
    inline constexpr CLSID Clsid = { 0x5c36979c, 0x4b69, 0x4ae1, { 0x9b, 0x76, 0x9d, 0x4b, 0x24, 0x9e, 0x56, 0x59 } };

    // The DLL's message-only window inside Explorer, and the messages it accepts.
    // Versioned: TrackSwipe asks an older copy still loaded in Explorer to stand down before loading this one.
    inline constexpr wchar_t WindowClass[] = L"TrackSwipe.Tap.36";
    /// wParam 1 hides the Start button, 0 gives it back to Explorer. lParam: space to leave before the first app button
    /// while it's hidden, in hundredths of an effective pixel (so a left-aligned taskbar starts as far in as the clock ends).
    inline constexpr UINT StartButton = WM_APP + 1;
    /// wParam 1 hides the taskbar's edge line, 0 gives it back.
    inline constexpr UINT EdgeLine = WM_APP + 2;
    /// Returns MAKELRESULT(Start buttons tracked, flags): bit 0 Start hidden, bit 1 edge hidden, bits 2+ edge lines tracked.
    inline constexpr UINT Query = WM_APP + 3;
    /// Development aid: writes the taskbar's XAML tree to %LOCALAPPDATA%\TrackSwipe\taskbar-tree.txt.
    inline constexpr UINT Dump = WM_APP + 4;
    /// Larger system tray icons (the overflow chevron, network, volume, battery): wParam is their glyph size and lParam
    /// the space added beside each, both in hundredths of an effective pixel. wParam 0 gives them back to Explorer.
    inline constexpr UINT TrayIcons = WM_APP + 5;
    /// wParam 1 hides the running-app indicators under taskbar buttons, 0 gives them back.
    inline constexpr UINT Indicators = WM_APP + 6;
    /// Tray text (the clock, battery percentage) and app buttons' titles, to go with larger icons: wParam its size (or
    /// FollowWindows) and lParam how far to move it down (negative: up), both in hundredths of an effective pixel.
    /// wParam 0 gives it back to Explorer.
    inline constexpr UINT TrayText = WM_APP + 7;
    /// TrayText's wParam for text that keeps Windows' size (and so follows the system's Text size setting), only aligned.
    inline constexpr WPARAM FollowWindows = 1;
    /// App buttons' icons: wParam their size and lParam the space added between buttons, both in hundredths of an
    /// effective pixel (icons drawn sharp from the shell's own). wParam 0 gives them back to Explorer.
    inline constexpr UINT AppIcons = WM_APP + 8;
    /// A newer TrackSwipe's DLL has taken over: ignore Explorer from now on (sent after giving every option back).
    inline constexpr UINT Retire = WM_APP + 9;
    /// What stands in for the app buttons, and whether TrackSwipe's dock is on (lParam 1: windows then minimize into
    /// its icons). wParam: 0 the buttons themselves, 1 the name of the app in front as a Mac's menu bar shows it (a click
    /// shows its menu, from the dock), 2 the virtual desktops as GNOME's top bar shows them (a click opens Mission
    /// Control). 0, 0 gives the taskbar back as Explorer draws it.
    inline constexpr UINT AppName = WM_APP + 10;
    /// How see-through the taskbar's background is: wParam in percent, 0 (Explorer's own) to 100 (clear).
    inline constexpr UINT Transparency = WM_APP + 11;
    /// wParam 1 puts the date and time in the middle of the taskbar, as GNOME's top bar shows them ("Nov 10  7:50 PM"),
    /// Windows' own clock hidden meanwhile; 0 gives the clock back.
    inline constexpr UINT CentreClock = WM_APP + 12;
    /// wParam 1 makes the taskbar black whatever Windows' mode (its text and icons white, as on a dark taskbar); 0 gives
    /// it back. (2 is a development aid: the light theme alone.)
    inline constexpr UINT Black = WM_APP + 13;
}
