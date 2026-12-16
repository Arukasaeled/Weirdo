//! Synchronous, one-shot UIA calls for a non-UI worker. No COM pointers cross threads.
use base64::{engine::general_purpose::STANDARD, Engine as _};
use serde_json::{json, Value};
use std::mem::size_of;
use windows::{
    core::{Owned, BSTR, PWSTR},
    Win32::{
        Foundation::{HWND, POINT, RECT},
        Graphics::Gdi::*,
        System::{
            Com::{
                CoCreateInstance, CoInitializeEx, CoUninitialize, CLSCTX_INPROC_SERVER,
                COINIT_MULTITHREADED,
            },
            Ole::{
                SafeArrayGetDim, SafeArrayGetElement, SafeArrayGetElemsize, SafeArrayGetLBound,
                SafeArrayGetUBound,
            },
            Threading::{
                OpenProcess, QueryFullProcessImageNameW, PROCESS_NAME_WIN32,
                PROCESS_QUERY_LIMITED_INFORMATION,
            },
            Variant::{VT_ARRAY, VT_BOOL, VT_I4},
        },
        UI::{Accessibility::*, HiDpi::*, WindowsAndMessaging::*},
    },
};

const UNAVAILABLE: &str = "无法读取当前焦点对象";
const PROTECTED: &str = "此控件受保护或不支持局部预览";
const CHANGED: &str = "焦点对象或位置已变化，请重新选择";
const COVERED: &str = "目标未完整显示或被遮挡";
const IMAGE_ERROR: &str = "无法生成局部预览";

/// Call before showing the launcher. Never requests pixels, values or text patterns.
pub fn capture() -> Result<Value, String> {
    with_uia(|uia, cache| Ok(focus(uia, cache)?.anchor))
}

/// Only for an explicit user request, after returning focus to the original app.
pub fn preview(anchor: &Value) -> Result<String, String> {
    if anchor["source"] != "uia" || anchor["canPreview"] != true {
        return Err(PROTECTED.into());
    }
    with_uia(|uia, cache| {
        let target = focus(uia, cache)?;
        target.verify(uia, anchor)?;
        let surface = target.visible_surface()?;
        let pixels = read_pixels(surface, target.rect)?;
        if target.visible_surface()? != surface {
            return Err(CHANGED);
        }
        // Discard the pixels if a focus, layout or protection change raced the copy.
        focus(uia, cache)?.verify(uia, anchor)?;
        encode_png(target.rect, pixels)
    })
}

fn with_uia<T>(
    run: impl FnOnce(&IUIAutomation, &IUIAutomationCacheRequest) -> Result<T, &'static str>,
) -> Result<T, String> {
    struct Apartment {
        previous_dpi: DPI_AWARENESS_CONTEXT,
    }
    impl Drop for Apartment {
        fn drop(&mut self) {
            unsafe {
                if !self.previous_dpi.0.is_null() {
                    SetThreadDpiAwarenessContext(self.previous_dpi);
                }
                CoUninitialize();
            }
        }
    }

    unsafe {
        CoInitializeEx(None, COINIT_MULTITHREADED)
            .ok()
            .map_err(|_| UNAVAILABLE)?;
        // UIA bounding rectangles and hit tests use physical screen pixels.
        let apartment = Apartment {
            previous_dpi: SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2),
        };
        if apartment.previous_dpi.0.is_null() {
            return Err(UNAVAILABLE.into());
        }
        let uia: IUIAutomation2 = CoCreateInstance(&CUIAutomation8, None, CLSCTX_INPROC_SERVER)
            .map_err(|_| UNAVAILABLE)?;
        uia.SetConnectionTimeout(500).map_err(|_| UNAVAILABLE)?;
        uia.SetTransactionTimeout(500).map_err(|_| UNAVAILABLE)?;
        let cache = uia.CreateCacheRequest().map_err(|_| UNAVAILABLE)?;
        // Fetch structure in one provider call. Never cache Name (may contain user data).
        for property in [
            UIA_IsPasswordPropertyId,
            UIA_IsValuePatternAvailablePropertyId,
            UIA_IsTextPatternAvailablePropertyId,
            UIA_ControlTypePropertyId,
            UIA_ProcessIdPropertyId,
            UIA_HasKeyboardFocusPropertyId,
            UIA_IsOffscreenPropertyId,
            UIA_IsEnabledPropertyId,
            UIA_BoundingRectanglePropertyId,
            UIA_NativeWindowHandlePropertyId,
            UIA_RuntimeIdPropertyId,
            UIA_FrameworkIdPropertyId,
            UIA_ClassNamePropertyId,
            UIA_AutomationIdPropertyId,
        ] {
            cache.AddProperty(property).map_err(|_| UNAVAILABLE)?;
        }
        run(&uia, &cache).map_err(String::from)
    }
}

#[allow(non_upper_case_globals)]
fn role(id: UIA_CONTROLTYPE_ID) -> &'static str {
    match id {
        UIA_ButtonControlTypeId => "button",
        UIA_CalendarControlTypeId => "calendar",
        UIA_CheckBoxControlTypeId => "checkbox",
        UIA_ComboBoxControlTypeId => "combobox",
        UIA_EditControlTypeId => "edit",
        UIA_HyperlinkControlTypeId => "link",
        UIA_ImageControlTypeId => "image",
        UIA_ListItemControlTypeId => "listitem",
        UIA_ListControlTypeId => "list",
        UIA_MenuControlTypeId => "menu",
        UIA_MenuBarControlTypeId => "menubar",
        UIA_MenuItemControlTypeId => "menuitem",
        UIA_ProgressBarControlTypeId => "progressbar",
        UIA_RadioButtonControlTypeId => "radio",
        UIA_ScrollBarControlTypeId => "scrollbar",
        UIA_SliderControlTypeId => "slider",
        UIA_SpinnerControlTypeId => "spinner",
        UIA_StatusBarControlTypeId => "statusbar",
        UIA_TabControlTypeId => "tablist",
        UIA_TabItemControlTypeId => "tab",
        UIA_TextControlTypeId => "text",
        UIA_ToolBarControlTypeId => "toolbar",
        UIA_ToolTipControlTypeId => "tooltip",
        UIA_TreeControlTypeId => "tree",
        UIA_TreeItemControlTypeId => "treeitem",
        UIA_CustomControlTypeId => "custom",
        UIA_GroupControlTypeId => "group",
        UIA_ThumbControlTypeId => "thumb",
        UIA_DataGridControlTypeId => "grid",
        UIA_DataItemControlTypeId => "gridcell",
        UIA_DocumentControlTypeId => "document",
        UIA_SplitButtonControlTypeId => "splitbutton",
        UIA_WindowControlTypeId => "window",
        UIA_PaneControlTypeId => "pane",
        UIA_HeaderControlTypeId => "header",
        UIA_HeaderItemControlTypeId => "headeritem",
        UIA_TableControlTypeId => "table",
        UIA_TitleBarControlTypeId => "titlebar",
        UIA_SeparatorControlTypeId => "separator",
        UIA_SemanticZoomControlTypeId => "semanticzoom",
        UIA_AppBarControlTypeId => "appbar",
        _ => "unknown",
    }
}

fn app_name(pid: u32) -> Option<String> {
    unsafe {
        let process = Owned::new(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid).ok()?);
        let mut path = [0u16; 1024];
        let mut len = path.len() as u32;
        QueryFullProcessImageNameW(
            *process,
            PROCESS_NAME_WIN32,
            PWSTR(path.as_mut_ptr()),
            &mut len,
        )
        .ok()?;
        let name = path[..len as usize].rsplit(|&c| c == b'\\' as u16).next()?;
        String::from_utf16(name).ok().filter(|s| !s.is_empty())
    }
}

fn runtime_id(element: &IUIAutomationElement) -> Option<Vec<i32>> {
    unsafe {
        // The VARIANT owns the SAFEARRAY. Keep it alive until the last integer is copied.
        let value = element
            .GetCachedPropertyValueEx(UIA_RuntimeIdPropertyId, true)
            .ok()?;
        if value.vt() != (VT_ARRAY | VT_I4) {
            return None;
        }
        let array = value.Anonymous.Anonymous.Anonymous.parray;
        if array.is_null() || SafeArrayGetDim(array) != 1 || SafeArrayGetElemsize(array) != 4 {
            return None;
        }
        let first = SafeArrayGetLBound(array, 1).ok()?;
        let last = SafeArrayGetUBound(array, 1).ok()?;
        if !(0..64).contains(&last.checked_sub(first)?) {
            return None;
        }
        (first..=last)
            .map(|index| {
                let mut id = 0i32;
                SafeArrayGetElement(array, &index, (&mut id as *mut i32).cast()).ok()?;
                Some(id)
            })
            .collect()
    }
}

fn cached_bool(element: &IUIAutomationElement, key: UIA_PROPERTY_ID) -> Option<bool> {
    // Win32 buttons omit unavailable patterns. Accept UIA's false default only
    // for pattern availability, never for password, visibility or enabled state.
    let pattern =
        key == UIA_IsValuePatternAvailablePropertyId || key == UIA_IsTextPatternAvailablePropertyId;
    let value = unsafe { element.GetCachedPropertyValueEx(key, !pattern).ok()? };
    if value.vt() != VT_BOOL {
        return None;
    }
    bool::try_from(&value).ok()
}

fn identifier(value: windows::core::Result<BSTR>) -> Option<String> {
    let text = value.ok()?;
    if text.is_empty() || text.len() > 96 {
        return None;
    }
    let text = text.to_string();
    text.bytes()
        .all(|b| b.is_ascii_alphanumeric() || b"_.:#-".contains(&b))
        .then_some(text)
}

fn structure(element: &IUIAutomationElement) -> Result<Value, &'static str> {
    unsafe {
        if element.CachedIsPassword().map_err(|_| PROTECTED)?.as_bool() {
            return Err(PROTECTED);
        }
        let kind = element.CachedControlType().map_err(|_| UNAVAILABLE)?;
        let mut info = json!({"role": role(kind), "controlType": kind.0});
        for (key, property) in [
            ("automationId", element.CachedAutomationId()),
            ("className", element.CachedClassName()),
            ("frameworkId", element.CachedFrameworkId()),
        ] {
            if let Some(id) = identifier(property) {
                info[key] = Value::String(id);
            }
        }
        Ok(info)
    }
}

// A provider may use the Name of a menu item or button for a filename, account
// or document excerpt. Only publish recognized command captions verbatim.
fn command_label(label: &BSTR) -> Option<String> {
    if label.len() > 16 {
        return None;
    }
    let text = label.to_string();
    match text.to_ascii_lowercase().as_str() {
        "ok" | "cancel" | "apply" | "open" | "save" | "save as" | "close" | "copy" | "paste"
        | "delete" | "send" | "submit" | "search" | "next" | "back" | "retry" | "refresh"
        | "确定" | "取消" | "应用" | "打开" | "保存" | "另存为" | "关闭" | "复制" | "粘贴"
        | "删除" | "发送" | "提交" | "搜索" | "下一步" | "返回" | "重试" | "刷新" => {
            Some(text)
        }
        _ => None,
    }
}

fn is_action(element: &IUIAutomationElement, anchor: &Value) -> bool {
    matches!(
        anchor["role"].as_str(),
        Some("button" | "checkbox" | "radio" | "menuitem")
    ) && !matches!(
        anchor["parent"]["role"].as_str(),
        None | Some("edit" | "combobox" | "spinner")
    ) && cached_bool(element, UIA_IsPasswordPropertyId) == Some(false)
        && cached_bool(element, UIA_IsValuePatternAvailablePropertyId) == Some(false)
        && cached_bool(element, UIA_IsTextPatternAvailablePropertyId) == Some(false)
}

struct Focus {
    element: IUIAutomationElement,
    root: HWND,
    rect: RECT,
    anchor: Value,
}

fn visible_window(hwnd: HWND) -> bool {
    unsafe { IsWindowVisible(hwnd).as_bool() && !IsIconic(hwnd).as_bool() }
}

fn focus(uia: &IUIAutomation, cache: &IUIAutomationCacheRequest) -> Result<Focus, &'static str> {
    unsafe {
        let root = GetForegroundWindow();
        let mut pid = 0;
        if root.is_invalid()
            || !visible_window(root)
            || GetWindowThreadProcessId(root, Some(&mut pid)) == 0
            || pid == std::process::id()
        {
            return Err(UNAVAILABLE);
        }
        let mut affinity = 0;
        let known_affinity = GetWindowDisplayAffinity(root, &mut affinity).is_ok();
        if affinity != WDA_NONE.0 {
            return Err(PROTECTED);
        }
        let element = uia
            .GetFocusedElementBuildCache(cache)
            .map_err(|_| UNAVAILABLE)?;
        let mut anchor = structure(&element)?;
        let native = element
            .CachedNativeWindowHandle()
            .map_err(|_| UNAVAILABLE)?;
        if element.CachedProcessId().map_err(|_| UNAVAILABLE)? as u32 != pid
            || !element
                .CachedHasKeyboardFocus()
                .map_err(|_| UNAVAILABLE)?
                .as_bool()
            || (!native.is_invalid()
                && (!visible_window(native) || GetAncestor(native, GA_ROOT) != root))
        {
            return Err(CHANGED);
        }
        anchor["source"] = json!("uia");
        anchor["app"] = Value::String(app_name(pid).ok_or(UNAVAILABLE)?);
        anchor["processId"] = json!(pid);
        anchor["windowHandle"] = json!(format!("{:x}", root.0 as usize));
        if let Some(id) = runtime_id(&element) {
            anchor["runtimeId"] = json!(id);
        }
        if let Some(enabled) = cached_bool(&element, UIA_IsEnabledPropertyId) {
            anchor["enabled"] = json!(enabled);
        }
        if let Some(offscreen) = cached_bool(&element, UIA_IsOffscreenPropertyId) {
            anchor["offscreen"] = json!(offscreen);
        }
        let rect = element.CachedBoundingRectangle().unwrap_or_default();
        let width = rect.right.saturating_sub(rect.left);
        let height = rect.bottom.saturating_sub(rect.top);
        if width > 0 && height > 0 {
            anchor["bounds"] =
                json!({"x": rect.left, "y": rect.top, "width": width, "height": height});
        }
        if let Ok(parent) = uia
            .RawViewWalker()
            .and_then(|w| w.GetParentElementBuildCache(&element, cache))
        {
            if parent.CachedProcessId().ok() == Some(pid as i32) {
                anchor["parent"] = structure(&parent)?;
            }
        }

        let action = known_affinity && is_action(&element, &anchor);
        if action {
            if let Some(label) = element.CurrentName().ok().as_ref().and_then(command_label) {
                anchor["name"] = Value::String(label);
            }
        }
        anchor["canPreview"] = json!(
            action
                && anchor["runtimeId"].is_array()
                && anchor["offscreen"] == false
                && preview_size(rect).is_some()
        );
        if root != GetForegroundWindow()
            || !element
                .CurrentHasKeyboardFocus()
                .map_err(|_| CHANGED)?
                .as_bool()
        {
            return Err(CHANGED);
        }
        Ok(Focus {
            element,
            root,
            rect,
            anchor,
        })
    }
}

fn preview_size(rect: RECT) -> Option<(i32, i32)> {
    let width = rect.right.checked_sub(rect.left)?;
    let height = rect.bottom.checked_sub(rect.top)?;
    ((1..=640).contains(&width) && (1..=240).contains(&height)).then_some((width, height))
}

fn contains(outer: RECT, inner: RECT) -> bool {
    inner.left >= outer.left
        && inner.right <= outer.right
        && inner.top >= outer.top
        && inner.bottom <= outer.bottom
}

// Reject even a small overlapping sibling between hit-test points. Bound the walk
// because windows can be reordered or destroyed during enumeration.
fn first_intersection(parent: Option<HWND>, area: RECT) -> Result<Option<HWND>, &'static str> {
    unsafe {
        let mut current = GetTopWindow(parent);
        for _ in 0..512 {
            let Ok(hwnd) = current else { return Ok(None) };
            if visible_window(hwnd) {
                let mut r = RECT::default();
                GetWindowRect(hwnd, &mut r).map_err(|_| COVERED)?;
                if r.left < area.right
                    && r.right > area.left
                    && r.top < area.bottom
                    && r.bottom > area.top
                {
                    return Ok(Some(hwnd));
                }
            }
            current = GetWindow(hwnd, GW_HWNDNEXT);
        }
    }
    Err(COVERED)
}

impl Focus {
    fn points(&self) -> [POINT; 5] {
        let r = self.rect;
        let x = r.left.midpoint(r.right - 1);
        let y = r.top.midpoint(r.bottom - 1);
        [
            POINT { x, y },
            POINT {
                x: r.left,
                y: r.top,
            },
            POINT {
                x: r.right - 1,
                y: r.top,
            },
            POINT {
                x: r.left,
                y: r.bottom - 1,
            },
            POINT {
                x: r.right - 1,
                y: r.bottom - 1,
            },
        ]
    }

    fn verify(&self, uia: &IUIAutomation, anchor: &Value) -> Result<(), &'static str> {
        // Equality includes the fresh runtime ID, process, foreground HWND, role and bounds.
        if &self.anchor != anchor || self.anchor["canPreview"] != true {
            return Err(CHANGED);
        }
        unsafe {
            let raw = uia.RawViewCondition().map_err(|_| PROTECTED)?;
            let children = self
                .element
                .FindAll(TreeScope_Children, &raw)
                .map_err(|_| PROTECTED)?;
            if children.Length().map_err(|_| PROTECTED)? != 0 {
                return Err(PROTECTED);
            }
            for point in self.points() {
                let hit = uia.ElementFromPoint(point).map_err(|_| COVERED)?;
                if !uia
                    .CompareElements(&self.element, &hit)
                    .map_err(|_| COVERED)?
                    .as_bool()
                {
                    return Err(COVERED);
                }
            }
        }
        Ok(())
    }

    fn visible_surface(&self) -> Result<(HWND, RECT), &'static str> {
        unsafe {
            let mut affinity = 0;
            GetWindowDisplayAffinity(self.root, &mut affinity).map_err(|_| PROTECTED)?;
            if affinity != WDA_NONE.0 {
                return Err(PROTECTED);
            }
            let monitor = MonitorFromRect(&self.rect, MONITOR_DEFAULTTONULL);
            let mut info = MONITORINFO {
                cbSize: size_of::<MONITORINFO>() as u32,
                ..Default::default()
            };
            if !GetMonitorInfoW(monitor, &mut info).as_bool()
                || !contains(info.rcMonitor, self.rect)
                || first_intersection(None, self.rect)? != Some(self.root)
            {
                return Err(COVERED);
            }

            // Require one visible, opaque HWND under the entire control.
            let mut hwnd = self.root;
            for _ in 0..32 {
                let mut bounds = RECT::default();
                let mut pid = 0;
                GetWindowRect(hwnd, &mut bounds).map_err(|_| COVERED)?;
                let style = GetWindowLongW(hwnd, GWL_EXSTYLE) as u32;
                if !contains(bounds, self.rect)
                    || style & (WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_LAYOUTRTL).0 != 0
                    || GetWindowThreadProcessId(hwnd, Some(&mut pid)) == 0
                    || self.anchor["processId"] != pid
                {
                    return Err(COVERED);
                }
                if let Some(child) = first_intersection(Some(hwnd), self.rect)? {
                    hwnd = child;
                    continue;
                }
                if self.points().iter().all(|p| WindowFromPoint(*p) == hwnd)
                    && GetAncestor(hwnd, GA_ROOT) == self.root
                    && GetForegroundWindow() == self.root
                {
                    return Ok((hwnd, bounds));
                }
                break;
            }
        }
        Err(COVERED)
    }
}

fn read_pixels((hwnd, window): (HWND, RECT), area: RECT) -> Result<Vec<u8>, &'static str> {
    let (w, h) = preview_size(area).ok_or(PROTECTED)?;
    let x = area.left.checked_sub(window.left).ok_or(COVERED)?;
    let y = area.top.checked_sub(window.top).ok_or(COVERED)?;
    if hwnd.is_invalid() || !contains(window, area) {
        return Err(COVERED);
    }
    unsafe {
        // Use only this window's DC. No desktop DC, CAPTUREBLT, PrintWindow or padding.
        let dc = GetDCEx(
            Some(hwnd),
            None,
            DCX_WINDOW | DCX_CACHE | DCX_CLIPSIBLINGS | DCX_CLIPCHILDREN,
        );
        if dc.is_invalid() {
            return Err(IMAGE_ERROR);
        }
        let pixels = copy_bitmap(dc, x, y, w, h);
        let _ = ReleaseDC(Some(hwnd), dc);
        pixels
    }
}

// The source DC remains valid until ReleaseDC. Width and height are bounded by preview_size.
unsafe fn copy_bitmap(dc: HDC, x: i32, y: i32, w: i32, h: i32) -> Result<Vec<u8>, &'static str> {
    let bitmap = Owned::new(CreateCompatibleBitmap(dc, w, h));
    if bitmap.is_invalid() {
        return Err(IMAGE_ERROR);
    }
    let memory = CreateCompatibleDC(Some(dc));
    if memory.is_invalid() {
        return Err(IMAGE_ERROR);
    }
    let previous = SelectObject(memory, (*bitmap).into());
    let copied =
        !previous.is_invalid() && BitBlt(memory, 0, 0, w, h, Some(dc), x, y, SRCCOPY).is_ok();
    if !previous.is_invalid() {
        SelectObject(memory, previous);
    }
    let _ = DeleteDC(memory);
    if !copied {
        return Err(IMAGE_ERROR);
    }

    // Top-down 32bpp rows need no stride padding. Do not expose the unused high byte.
    let mut info = BITMAPINFO {
        bmiHeader: BITMAPINFOHEADER {
            biSize: size_of::<BITMAPINFOHEADER>() as u32,
            biWidth: w,
            biHeight: -h,
            biPlanes: 1,
            biBitCount: 32,
            biCompression: BI_RGB.0,
            ..Default::default()
        },
        ..Default::default()
    };
    let mut pixels = vec![0u8; (w * h * 4) as usize];
    if GetDIBits(
        dc,
        *bitmap,
        0,
        h as u32,
        Some(pixels.as_mut_ptr().cast()),
        &mut info,
        DIB_RGB_COLORS,
    ) != h
    {
        return Err(IMAGE_ERROR);
    }
    for pixel in pixels.as_chunks_mut::<4>().0 {
        pixel.swap(0, 2);
        pixel[3] = 255;
    }
    Ok(pixels)
}

fn encode_png(rect: RECT, pixels: Vec<u8>) -> Result<String, &'static str> {
    let (w, h) = preview_size(rect).ok_or(PROTECTED)?;
    let mut png = Vec::new();
    let mut encoder = png::Encoder::new(&mut png, w as u32, h as u32);
    encoder.set_color(png::ColorType::Rgba);
    encoder.set_depth(png::BitDepth::Eight);
    let mut writer = encoder.write_header().map_err(|_| IMAGE_ERROR)?;
    writer.write_image_data(&pixels).map_err(|_| IMAGE_ERROR)?;
    writer.finish().map_err(|_| IMAGE_ERROR)?;
    Ok(format!("data:image/png;base64,{}", STANDARD.encode(png)))
}
