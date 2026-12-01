# Can the compositor blur what is behind the player's window? (2026-11-27)

Question: the Frost Glass theme ships a *snapshot* of whatever is behind the
window (`GlassBackdrop`), because DWM's blur-behind paths paint nothing here. Is
there a path that gives a **live** blur of the content behind the window?

Short answer: yes, the compositor can do it - `Compositor.CreateHostBackdropBrush()`
in a DirectComposition visual attached to the window paints a live, soft blur of
what is behind it, in a WPF window, on this build. It is **not usable behind the
player's chrome**, because that visual is composited *above* WPF's content: a
full-window sheet covers the UI instead of sitting under it.

## What made it work

Three things, each of them a silent failure before the fix:

1. **The interop declaration.** `ICompositorDesktopInterop`
   (`29E691FA-4567-4DCA-B319-D0F207EB6807`) must be declared with **no**
   `IInspectable` methods listed:
   ```csharp
   [ComImport, Guid("29E691FA-4567-4DCA-B319-D0F207EB6807"),
    InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
   interface ICompositorDesktopInterop
   {
       void CreateDesktopWindowTarget(IntPtr hwnd, bool isTopmost, out IntPtr target);
   }
   ```
   Listing `GetIids`/`GetRuntimeClassName`/`GetTrustLevel` shifts the method off
   its vtable slot: the call then returns **S_OK with a null target**, which reads
   exactly like "this window is not eligible".
2. **A `DispatcherQueue` on the calling thread.** `CreateDispatcherQueueController`
   from `CoreMessaging.dll` with `threadType = 2` (current) and
   `apartmentType = 2` (STA). Without it the call fails with
   `E_ACCESSDENIED`, "The caller must initialize DispatcherQueue on this thread".
3. **A `ContainerVisual` as the target's root**, with the `SpriteVisual` as its
   child. A `SpriteVisual` assigned directly as `Root` attaches, sets its brush and
   reports success, and paints nothing.

Also: the `DesktopWindowTarget` out-parameter must be taken as `IntPtr` and wrapped
with `MarshalInspectable<DesktopWindowTarget>.FromAbi`. Declaring it as the
projected class faults with `0xC0000005` inside the call.

## Measured

Environment as the earlier probe: Windows 11 26H2 build 26300, maximized backdrop
painted in 45 px magenta stripes on white (`bench/white-backdrop.ps1`), probes at
120,120 700x420 (1050x630 physical at 150 %). Windows are topmost, so anything
visible through them came from the backdrop.

| Variant | Window | Centre pixel | What was on screen |
| --- | --- | --- | --- |
| `dcompsolid` (colour brush) | WinForms child HWND | `0,255,0` | solid green, fills the window |
| `host` (host backdrop brush) | WinForms child HWND | `237,141,186` | **live soft blur** of the stripes |
| `dcompsolid` | WPF top-level window | `0,255,0` | solid green, fills the window |
| `host` | WPF top-level window | `237,141,186` | **live soft blur** of the stripes |

The blur is the real thing: the sharp 45 px stripe edges become a smooth wash, and
it follows content that changes behind the window rather than a snapshot.

## Why it cannot go behind the player's chrome

The composed sheet is drawn **above** WPF's own content in the same window: with the
probe's window filled by the green sprite, the probe's own centred text disappears.
A WPF window's content is presented as a DWM redirection surface, and this visual
tree composites over it, so a full-window glass sheet would cover the title bar,
transport bar and sidebar rather than sit beneath them. Ordering the two is not
adjustable - there is no "behind the client area" slot for a composition visual on a
window that still paints itself.

Making the sheet the player's *own* visible surface would mean drawing the whole UI
in that visual tree (a WinUI/DComp rewrite of the shell), not a theme change.

## What this changes about the earlier probe

`docs/benchmarks/2026-11-27-wpf-glass-probe.md` concluded that no path works. Two
of its statements need correcting, both re-measured here:

- The DWM **system backdrop does composite**; it just paints a flat
  wallpaper-derived surface, not the content behind the window (`DWMSBT_MAINWINDOW`
  and `DWMSBT_TRANSIENTWINDOW` both moved the centre pixel from `147,27,80` - the
  theme's fill over black - to `228,108,161` and `217,97,150`). Its explanation
  ("no non-client area to paint into") is therefore wrong.
- The legacy accent policy (`ACCENT_ENABLE_BLURBEHIND` /
  `ACCENT_ENABLE_ACRYLICBLURBEHIND`, flags 0 and 2, layered and non-layered) still
  paints nothing, which is what the theme's snapshot path works around.

## Where the finding stands

The snapshot path stays as what the theme uses. Making it live means re-capturing on
a timer, which is a product decision with a measurable cost, not a platform
capability question.
