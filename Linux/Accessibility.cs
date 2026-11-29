using System.Runtime.InteropServices;

namespace StreamSift;

/// <summary>Sets accessible properties that Gir.Core does not bind.</summary>
internal static partial class Accessibility
{
    private const nuint StringType = 16 << 2; // G_TYPE_STRING
    private const int ValueSize = 24;         // sizeof(GValue) on 64-bit platforms

    /// <summary>Names a widget for screen readers, as GTK 4 does not name list rows from their content.</summary>
    internal static void SetLabel(Gtk.Widget widget, string label)
    {
        nint value = Marshal.AllocHGlobal(ValueSize);
        try
        {
            for (int i = 0; i < ValueSize; i++) Marshal.WriteByte(value, i, 0);
            ValueInit(value, StringType);
            ValueSetString(value, label);
            int[] properties = [(int)Gtk.AccessibleProperty.Label];
            UpdatePropertyValue(widget.Handle.DangerousGetHandle(), 1, properties, value);
            ValueUnset(value);
        }
        finally { Marshal.FreeHGlobal(value); }
    }

    [LibraryImport("libgtk-4.so.1", EntryPoint = "gtk_accessible_update_property_value")]
    private static partial void UpdatePropertyValue(nint accessible, int count, int[] properties, nint values);

    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_value_init")]
    private static partial nint ValueInit(nint value, nuint type);

    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_value_set_string", StringMarshalling = StringMarshalling.Utf8)]
    private static partial void ValueSetString(nint value, string text);

    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_value_unset")]
    private static partial void ValueUnset(nint value);
}
