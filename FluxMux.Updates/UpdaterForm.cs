using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace FluxMux.Updates;

/// <summary>
/// Progress dialog shown while the standalone updater runs. Displays the current step,
/// a progress bar (determinate when byte counts are known, marquee otherwise), and a
/// final "Restart AI-FluxMux" / "Close" button once the update finishes.
/// </summary>
public sealed class UpdaterForm : Form
{
    private readonly Label _titleLabel;
    private readonly Label _statusLabel;
    private readonly ProgressBar _progressBar;
    private readonly Label _progressLabel;
    private readonly Button _actionButton;
    private readonly TextBox _detailBox;

    private string _action = "Close";
    private Action? _actionCallback;
    private bool _finished;
    // When true, Finish() only records the result without enabling the action button. Used by
    // the batch updater so each component's step does not pop the "Restart AI-FluxMux" button
    // after the first step — the button appears only once, when the whole batch is done.
    private bool _suppressFinish;

    // Throttle progress UI updates to reduce flicker during fast downloads.
    private readonly System.Windows.Forms.Timer _progressTimer;
    private long _pendingBytesDone;
    private long _pendingTotalBytes;
    private bool _progressDirty;

    /// <summary>True once <see cref="Finish"/> has been called (the form is no longer in progress).</summary>
    public bool IsFinished => _finished;

    /// <summary>
    /// When true, <see cref="Finish"/> records the result but does not enable the action button.
    /// The batch updater sets this before running each component step so the "Restart AI-FluxMux"
    /// button does not appear after the first step; it clears this and calls Finish once, after
    /// all steps complete, so the button appears exactly once at the end.
    /// </summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool SuppressFinish
    {
        get => _suppressFinish;
        set => _suppressFinish = value;
    }

    public UpdaterForm(string title)
    {
        // DPI-aware: scale all controls with the system font/DPI.
        AutoScaleMode = AutoScaleMode.Font;
        // Sizable (not FixedDialog) so the user can resize the dialog to see update errors
        // that would otherwise scroll out of sight. The detail box grows with the form.
        FormBorderStyle = FormBorderStyle.Sizable;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = true;
        MinimizeBox = true;
        ShowInTaskbar = true;
        Text = "AI-FluxMux Updater";
        // Double-buffer the form to reduce flicker during frequent progress updates.
        DoubleBuffered = true;

        _titleLabel = new Label
        {
            Text = title,
            Font = new Font("Segoe UI", 12F, FontStyle.Bold),
            AutoSize = true,
            // MaximumSize is set below from a DPI-aware measurement so a long title
            // truncates instead of widening the dialog past the progress bar.
            AutoEllipsis = true,
            Margin = new Padding(0, 0, 0, 6)
        };

        _statusLabel = new Label
        {
            Text = "Starting...",
            AutoSize = true,
            // MaximumSize is set below from a DPI-aware measurement. Status lines come
            // from console output and can be long; without a cap the label grows wider
            // than the progress bar, the GrowOnly FlowLayoutPanel widens, and the form
            // overflows the dialog. Capping + AutoEllipsis keeps the dialog width fixed.
            AutoEllipsis = true,
            Margin = new Padding(0, 0, 0, 6)
        };

        _progressBar = new ProgressBar
        {
            Style = ProgressBarStyle.Marquee,
            MarqueeAnimationSpeed = 30,
            Height = 18,
            // Width is set below from a DPI-aware measurement.
            Margin = new Padding(0, 0, 0, 4)
        };

        _progressLabel = new Label
        {
            Text = string.Empty,
            AutoSize = true,
            Font = new Font("Segoe UI", 9F, FontStyle.Regular),
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(0, 0, 0, 2)
        };

        _detailBox = new TextBox
        {
            Text = string.Empty,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true,
            BackColor = SystemColors.Window,
            BorderStyle = BorderStyle.None,
            Font = new Font("Segoe UI", 9F, FontStyle.Regular),
            ForeColor = SystemColors.GrayText,
            MinimumSize = new Size(0, 120),
            Margin = new Padding(0, 0, 0, 0)
        };
        // The detail box is docked to FILL the form's middle region (between the top content
        // and the bottom button panel) so it grows with the dialog when the user resizes it —
        // letting them see update errors that would otherwise scroll out of sight. It is NOT
        // placed inside the auto-sized TableLayoutPanel (which would trap it at a fixed size).

        _actionButton = new Button
        {
            Text = "Close",
            Enabled = false,
            AutoSize = true,
            MinimumSize = new Size(160, 32)
        };
        _actionButton.Click += OnActionButtonClick;

        // Throttle progress UI updates to ~10 fps to reduce flicker during fast downloads.
        _progressTimer = new System.Windows.Forms.Timer { Interval = 100 };
        _progressTimer.Tick += (_, _) =>
        {
            if (!_progressDirty) return;
            _progressDirty = false;
            ApplyProgress(_pendingBytesDone, _pendingTotalBytes);
        };

        // DPI-aware content width: derive it from the title font so the progress bar
        // and detail label scale with the system DPI/font instead of using a static
        // pixel value. ~28 typical characters at the title size gives a comfortable
        // width that grows on high-DPI / large-font displays.
        // Cap the width at 480px to prevent the progress bar from being too wide
        // for the dialog on high-DPI or large-font displays.
        var titleFont = new Font("Segoe UI", 12F, FontStyle.Bold);
        var measuredWidth = TextRenderer.MeasureText("Updating llama-server", titleFont).Width + 80;
        var contentWidth = Math.Max(320, Math.Min(480, measuredWidth));
        titleFont.Dispose();

        // DPI-aware vertical spacing: derive the gap between the content block and the
        // action button from the font's line height so it scales with system DPI/font
        // instead of a static pixel value. This keeps the button from crowding/clipping
        // the status/detail text above it on high-DPI or large-font displays.
        var uiFont = SystemFonts.MessageBoxFont ?? new Font("Segoe UI", 9F);
        var gap = Math.Max(12, (int)Math.Round(uiFont.Height * 0.75f));
        var sidePad = Math.Max(24, (int)Math.Round(uiFont.Height * 0.8f));
        var topPad = Math.Max(16, (int)Math.Round(uiFont.Height * 0.6f));
        var bottomPad = Math.Max(12, (int)Math.Round(uiFont.Height * 0.5f));
        // (12/16 fix: the form is given a fixed, generous width (see below) so the content
        // block and the terminal can both use a symmetric side margin without the progress
        // bar being cropped on the right. The terminal is wrapped in a Panel that honours
        // this padding (a bare TextBox ignores Padding for its text area), giving it the
        // same left inset as the title/status/progress block above it.)
        uiFont.Dispose();

        _progressBar.Width = contentWidth;
        _progressBar.Anchor = AnchorStyles.None;
        _titleLabel.MaximumSize = new Size(contentWidth, 0);
        _titleLabel.Anchor = AnchorStyles.None;
        _statusLabel.MaximumSize = new Size(contentWidth, 0);
        _statusLabel.Anchor = AnchorStyles.None;

        // Stack content top-to-bottom in a TableLayoutPanel with a single column.
        // Each control is Dock=Fill with HorizontalAlignment=Center, so the layout
        // engine centers them without manual Left assignment (which conflicted with
        // the FlowLayoutPanel's own layout and caused off-centre rendering).
        //
        // The TableLayoutPanel is wrapped in a Panel (Dock=Top, AutoSize=GrowOnly) so the
        // TableLayoutPanel can be centered horizontally within the form. A Dock=Top
        // TableLayoutPanel spans the full form width, but its single AutoSize column sizes to
        // the content width and is left-aligned within the panel, leaving extra space on the
        // right. That made the progress bar (and other controls) appear shifted left, with the
        // right end closer to the dialog edge than the left end. Wrapping the TableLayoutPanel
        // in a Panel and centering the TableLayoutPanel within the Panel fixes this: the
        // TableLayoutPanel's width is its AutoSize width (column + padding), and it sits in
        // the middle of the Panel with equal margins on both sides.
        var contentWrapper = new Panel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowOnly,
            Dock = DockStyle.Top,
        };
        var content = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 4,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowOnly,
            Dock = DockStyle.None,
            Anchor = AnchorStyles.Top,
            Padding = new Padding(sidePad, topPad, sidePad, gap),
            // Let the column size to the widest control (the progress bar).
            ColumnStyles = { new ColumnStyle(SizeType.AutoSize) },
            // Each row sizes to its content.
            RowStyles =
            {
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize),
            }
        };
        // Center the TableLayoutPanel within the wrapper Panel. The wrapper spans the full
        // form width (Dock=Top), and the TableLayoutPanel is centered within it.
        contentWrapper.Layout += (_, _) =>
        {
            if (content.Width > 0)
            {
                content.Left = Math.Max(0, (contentWrapper.ClientSize.Width - content.Width) / 2);
            }
        };

        void AddCentered(Control c, int row)
        {
            c.Dock = DockStyle.Fill;
            // For labels, center the text within the filled cell.
            if (c is Label lbl)
            {
                lbl.TextAlign = ContentAlignment.MiddleCenter;
            }
            content.Controls.Add(c, 0, row);
        }

        AddCentered(_titleLabel, 0);
        AddCentered(_statusLabel, 1);
        AddCentered(_progressBar, 2);
        AddCentered(_progressLabel, 3);

        // Center the action button horizontally in the button panel instead of
        // right-aligning it. The button is repositioned on layout so it stays
        // centered as the form width changes.
        // Use GrowOnly so the button panel never shrinks below its initial width.
        var buttonPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowOnly,
            Padding = new Padding(sidePad, 0, sidePad, bottomPad)
        };
        _actionButton.Anchor = AnchorStyles.None;
        buttonPanel.Controls.Add(_actionButton);
        buttonPanel.Layout += (s, e) =>
        {
            // Center the button horizontally within the panel's client area.
            _actionButton.Left = Math.Max(0, (buttonPanel.ClientSize.Width - _actionButton.Width) / 2);
            _actionButton.Top = 0;
        };

        // Dock order matters: the bottom button panel and the top content wrapper are docked
        // first, then the terminal panel is docked to FILL the remaining middle region. Because
        // it fills the leftover space, it grows and shrinks with the dialog as the user resizes it.
        //
        // (12/16 fix: the terminal is wrapped in a Panel that carries the side padding. A bare
        // TextBox ignores its Padding property for the text area, so the text sat flush against
        // the left edge with no margin. The Panel's Padding gives the terminal the same left
        // inset as the title/status/progress block above it.)
        var terminalPanel = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(sidePad, 0, sidePad, 0),
        };
        _detailBox.Dock = DockStyle.Fill;
        terminalPanel.Controls.Add(_detailBox);
        Controls.Add(buttonPanel);
        contentWrapper.Controls.Add(content);
        Controls.Add(contentWrapper);
        Controls.Add(terminalPanel);

        // Let the form size to its content once the controls have measured.
        // Use GrowOnly so the form never shrinks below the width established by
        // the progress bar on the first layout pass. GrowAndShrink would collapse
        // the form to the narrowest child ("Starting...") making the dialog ~half
        // the intended width and clipping the status/detail text.
        AcceptButton = _actionButton;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowOnly;
        // (12/16 fix: give the form a fixed, generous client width so the content block
        // (progress bar + symmetric side padding) and the terminal both fit with equal left
        // and right margins. Previously the form's minimum width was derived from
        // contentWidth + sidePad*2, but the content block's own padding made it wider than
        // that, so the block was pushed toward the right edge and the progress bar was
        // cropped. Setting the client width to the content block's full width (plus a small
        // breathing margin) keeps everything centred. GrowOnly still lets the user widen the
        // dialog to read long error text; it just never shrinks below this width.)
        var frameBorder = SystemInformation.FrameBorderSize.Width * 2;
        var desiredClientWidth = contentWidth + sidePad * 2 + 16;
        ClientSize = new Size(desiredClientWidth, ClientSize.Height);
        MinimumSize = new Size(desiredClientWidth + frameBorder, 0);
    }

    private void OnActionButtonClick(object? sender, EventArgs e)
    {
        var callback = _actionCallback;
        _actionCallback = null;
        _actionButton.Enabled = false;
        callback?.Invoke();
    }

    /// <summary>Updates the status text.</summary>
    public void SetStatus(string message)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => SetStatus(message)); return; }
        _statusLabel.Text = message;
    }

    /// <summary>Reports byte-level download progress. totalBytes < 0 means unknown total.</summary>
    public void SetProgress(long bytesDone, long totalBytes)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => SetProgress(bytesDone, totalBytes)); return; }

        // Store the latest values and let the timer apply them at ~10 fps to reduce flicker.
        _pendingBytesDone = bytesDone;
        _pendingTotalBytes = totalBytes;
        _progressDirty = true;
        if (!_progressTimer.Enabled)
        {
            _progressTimer.Start();
        }
    }

    private void ApplyProgress(long bytesDone, long totalBytes)
    {
        if (totalBytes > 0)
        {
            _progressBar.Style = ProgressBarStyle.Continuous;
            var percent = (int)Math.Min(100, (bytesDone * 100) / totalBytes);
            _progressBar.Value = Math.Max(0, Math.Min(100, percent));
            _progressLabel.Text = $"{FormatBytes(bytesDone)} / {FormatBytes(totalBytes)}  ({percent}%)";
        }
        else
        {
            _progressBar.Style = ProgressBarStyle.Marquee;
            _progressLabel.Text = FormatBytes(bytesDone) + " downloaded";
        }
    }

    /// <summary>Shows a detail line (e.g. the backup path) under the progress bar.</summary>
    public void SetDetail(string text)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => SetDetail(text)); return; }
        // Append the new line to the detail box and scroll to the bottom.
        _detailBox.AppendText(text + Environment.NewLine);
        _detailBox.ScrollToCaret();
    }

    /// <summary>
    /// Marks the update as finished and enables the action button.
    /// On success the button reads "Restart AI-FluxMux" (or "Close" if the app exe
    /// isn't found); on failure it reads "Close".
    /// </summary>
    public void Finish(bool succeeded, string summary, string? detail)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => Finish(succeeded, summary, detail)); return; }
        if (_finished) return;
        _finished = true;

        // Stop the progress throttle timer; we're done updating progress.
        _progressTimer.Stop();

        _progressBar.Style = ProgressBarStyle.Continuous;
        _progressBar.Value = 100;
        _statusLabel.Text = summary;
        if (!string.IsNullOrWhiteSpace(detail))
        {
            _detailBox.AppendText(detail + Environment.NewLine);
            _detailBox.ScrollToCaret();
        }

        if (succeeded)
        {
            var appExe = Path.Combine(AppContext.BaseDirectory, "FluxMux.Avalonia.exe");
            if (File.Exists(appExe))
            {
                _action = "Restart AI-FluxMux";
                _actionCallback = () =>
                {
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = appExe,
                            WorkingDirectory = AppContext.BaseDirectory,
                            UseShellExecute = true
                        });
                    }
                    catch
                    {
                        // If launch fails the form just closes; the user can start manually.
                    }
                    Close();
                };

                // Make the restart button the clear primary action: bigger, and the
                // form's default (Enter) button.
                _actionButton.Font = new Font("Segoe UI", 11F, FontStyle.Bold);
                AcceptButton = _actionButton;
            }
            else
            {
                _action = "Close";
                _actionCallback = Close;
            }
        }
        else
        {
            _action = "Close";
            _actionCallback = Close;
        }

        // Batch mode: record the result but do not enable the button yet. The batch caller
        // clears SuppressFinish and calls Finish again once all steps are done, so the
        // "Restart AI-FluxMux" button appears exactly once, at the end of the batch.
        if (_suppressFinish)
        {
            _finished = false; // allow the batch's final Finish call to run
            return;
        }

        _actionButton.Text = _action;
        _actionButton.Enabled = true;
        _actionButton.Focus();
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024)).ToString("0.#") + " MB";
        return (bytes / (1024.0 * 1024 * 1024)).ToString("0.##") + " GB";
    }
}