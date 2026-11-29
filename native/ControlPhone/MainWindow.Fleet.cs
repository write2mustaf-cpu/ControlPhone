using System.IO;
using System.Windows;
using System.Windows.Controls;
using ControlPhone.Core;
using Microsoft.Win32;

namespace ControlPhone;

/// <summary>Quản lý cả một trại máy: mẫu hình ảnh dùng chung và tệp kê khai thiết bị.</summary>
public partial class MainWindow
{
    /// <summary>Áp một mẫu lên danh sách máy và mở lại luồng của chúng (mức mới chỉ có hiệu lực khi mở lại).</summary>
    void ApplyPreset(FleetPreset p, List<string> ids)
    {
        foreach (var id in ids)
        {
            var d = manager.Get(id);
            if (d == null) continue;
            p.ApplyTo(Store.Meta(d.Id));
            d.Changed();
            manager.RestartSessions(d);
        }
        Store.Save();
        Ui.Toast(T("Đã áp mẫu {0} cho {1} máy", p.Name, ids.Count), "ok");
    }

    void DlgPresets()
    {
        var dlg = new Dlg(T("Mẫu hình ảnh dùng chung"), 720);
        dlg.AddNote(T("Một mẫu giữ mức hình của lưới và cửa sổ phóng to, cùng chế độ bàn phím PC. "
            + "Lưu từ một máy đã chỉnh sẵn, rồi áp cho cả nhóm — máy không đặt gì sẽ trở về mức chung."));

        var list = new StackPanel();
        var ids = SelIds();

        void Render()
        {
            list.Children.Clear();
            if (Store.State.Presets.Count == 0)
            {
                list.Children.Add(new TextBlock
                {
                    Text = T("Chưa có mẫu nào — chọn một máy đã chỉnh hình rồi bấm lưu."),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 8),
                });
                return;
            }
            foreach (var p in Store.State.Presets.ToList())
            {
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                var acts = new StackPanel { Orientation = Orientation.Horizontal };
                DockPanel.SetDock(acts, Dock.Right);
                var apply = Ui.Btn(T("Áp cho {0} máy", ids.Count), "check", "Primary", (_, _) =>
                {
                    if (ids.Count == 0) { Ui.Toast(T("Chưa chọn máy nào"), "err"); return; }
                    ApplyPreset(p, ids);
                });
                apply.IsEnabled = ids.Count > 0;
                acts.Children.Add(apply);
                acts.Children.Add(Ui.Btn("", "trash", "IconBtn", (_, _) =>
                {
                    FleetPreset.Remove(Store.State.Presets, p.Name);
                    Store.Save();
                    Render();
                    Ui.Toast(T("Đã xoá mẫu {0}", p.Name), "ok");
                }));
                var text = new StackPanel();
                text.Children.Add(new TextBlock { Text = p.Name, FontWeight = FontWeights.SemiBold });
                text.Children.Add(new TextBlock { Text = p.Describe(), Opacity = 0.7, FontSize = 11.5 });
                row.Children.Add(acts);
                row.Children.Add(text);
                list.Children.Add(row);
            }
        }

        dlg.Body.Children.Add(list);
        dlg.AddAction(T("Lưu mẫu từ máy đang chọn"), "save", () =>
        {
            if (ids.Count != 1) { Ui.Toast(T("Chọn đúng một máy để lưu mẫu"), "err"); return false; }
            var dev = manager.Get(ids[0]);
            if (dev == null) return false;
            var meta = Store.Meta(dev.Id);
            var name = dlg.AddInput(T("Tên mẫu"), dev.DisplayName, T("ví dụ: Máy yếu 480p"));
            var save = dlg.AddAction(T("Lưu"), "save", () =>
            {
                var err = FleetPreset.ValidateName(name.Text, Store.State.Presets.Select(p => p.Name));
                if (err != "") { Ui.Toast(T(err), "err"); return false; }
                if (Store.State.Presets.Count >= FleetPreset.MaxPresets)
                {
                    Ui.Toast(T("Đã đạt giới hạn {0} mẫu — xoá bớt trước", FleetPreset.MaxPresets), "err");
                    return false;
                }
                Store.State.Presets.Add(FleetPreset.Capture(meta, name.Text));
                Store.Save();
                Render();
                Ui.Toast(T("Đã lưu mẫu {0}", name.Text.Trim()), "ok");
                return false;
            }, "Primary");
            save.IsDefault = true;
            name.Focus();
            return false;
        }, "ok");
        Render();
        dlg.ShowDialog();
    }

    /// <summary>Tệp kê khai: mỗi máy một dòng, mở được bằng Excel (BOM UTF-8) — dùng để đối chiếu trại máy.</summary>
    void ExportFleet()
    {
        var rows = manager.Devices.Where(d => !d.Pending).Select(d => new FleetRow(
            d.Num, d.DisplayName, d.Model, d.Android, d.Transport ?? "", d.ActiveAddr ?? d.Serial,
            d.Status, d.Battery, Store.Meta(d.Id).Groups, d.Error)).ToList();
        if (rows.Count == 0) { Ui.Toast(T("Chưa có máy nào để xuất"), "err"); return; }

        var sfd = new SaveFileDialog
        {
            Filter = "CSV (*.csv)|*.csv",
            FileName = FleetExport.FileName(DateTime.Now),
            InitialDirectory = Path.Combine(Store.DataDir, "exports"),
            Title = T("Xuất danh sách máy"),
        };
        try { Directory.CreateDirectory(Path.Combine(Store.DataDir, "exports")); } catch { }
        if (sfd.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllBytes(sfd.FileName, FleetExport.Bytes(rows));
            Ui.Toast(T("Đã xuất {0} máy", rows.Count) + " → " + Path.GetFileName(sfd.FileName), "ok");
        }
        catch (Exception e) { Ui.Toast(e.Message, "err"); }
    }
}
