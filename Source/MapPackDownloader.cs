using System;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Net;
using System.Threading;
using System.Windows.Forms;

namespace mappy {
   /// <summary>
   /// Downloads the map pack zip and extracts it, reporting progress on the UI thread of the owner control.
   /// Shared by the preferences dialog and the startup "maps not found" prompt.
   /// </summary>
   internal class MapPackDownloader {
      /// <summary>percent is -1 while the size is unknown (marquee).</summary>
      public delegate void ProgressHandler(string status, int percent);
      /// <summary>packPath is the folder containing map.ini (null on error/cancel).</summary>
      public delegate void CompletedHandler(string packPath, Exception error, bool cancelled);

      public event ProgressHandler Progress;
      public event CompletedHandler Completed;

      private readonly Control m_owner;
      private WebClient m_client;
      private volatile bool m_cancel;
      private string m_temp;
      private string m_dest;

      public MapPackDownloader(Control owner) {
         m_owner = owner;
      }

      public bool Busy { get; private set; }

      /// <summary>
      /// Asks the user for the extraction folder and confirms. Returns null if the user backs out.
      /// </summary>
      public static string AskDestination(IWin32Window owner, string currentPackPath) {
         string initial = Application.StartupPath;
         try {
            if (!string.IsNullOrEmpty(currentPackPath)) {
               DirectoryInfo current = new DirectoryInfo(Path.GetFullPath(currentPackPath));
               if (current.Parent != null && current.Parent.Exists)
                  initial = current.Parent.FullName;
            }
         } catch { }

         using (FolderBrowserDialog browse = new FolderBrowserDialog()) {
            browse.Description = Program.GetLang("msg_mappack_download_browse");
            browse.SelectedPath = initial;
            if (browse.ShowDialog(owner) != DialogResult.OK)
               return null;

            string dest = browse.SelectedPath;
            string preview = IsRootFolder(dest, "Maps") ? dest : Path.Combine(dest, "Maps");
            if (MessageBox.Show(owner, string.Format(Program.GetLang("msg_mappack_download_confirm_text"), preview), Program.GetLang("msg_mappack_download_confirm_title"), MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
               return null;
            return dest;
         }
      }

      private static bool IsRootFolder(string folder, string root) {
         return string.Equals(Path.GetFileName(folder.TrimEnd('\\', '/')), root, StringComparison.OrdinalIgnoreCase);
      }

      public void Start(string dest) {
         if (Busy)
            throw new InvalidOperationException("Already downloading.");
         Busy = true;
         m_cancel = false;
         m_dest = dest;
         m_temp = Path.Combine(Path.GetTempPath(), "mappy_Maps.zip");
         RaiseProgress(Program.GetLang("config_map_mappack_connecting"), -1);

         try {
            //GitHub requires TLS 1.2, which .NET 4.0 doesn't enable by default (3072 = Tls12)
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch { }

            m_client = new WebClient();
            m_client.DownloadProgressChanged += client_DownloadProgressChanged;
            m_client.DownloadFileCompleted += client_DownloadFileCompleted;
            m_client.DownloadFileAsync(new Uri(Program.ResGlobal.GetString("config_mappack_url")), m_temp);
         } catch (Exception ex) {
            Finish(null, ex, false);
         }
      }

      public void Cancel() {
         m_cancel = true;
         WebClient client = m_client;
         if (client != null) {
            try { client.CancelAsync(); } catch { }
         }
      }

      private void client_DownloadProgressChanged(object sender, DownloadProgressChangedEventArgs e) {
         if (!Busy || m_cancel)
            return;
         if (e.TotalBytesToReceive > 0)
            RaiseProgress(string.Format(Program.GetLang("config_map_mappack_downloading"), e.BytesReceived / 1048576.0, e.TotalBytesToReceive / 1048576.0, e.ProgressPercentage), Math.Max(0, Math.Min(100, e.ProgressPercentage)));
         else
            RaiseProgress(string.Format(Program.GetLang("config_map_mappack_downloading"), e.BytesReceived / 1048576.0, 0.0, 0), -1);
      }

      private void client_DownloadFileCompleted(object sender, AsyncCompletedEventArgs e) {
         WebClient client = m_client;
         m_client = null;
         if (client != null)
            client.Dispose();

         if (e.Cancelled || m_cancel) {
            DeleteTemp();
            Finish(null, null, true);
            return;
         }
         if (e.Error != null) {
            DeleteTemp();
            Finish(null, e.Error, false);
            return;
         }

         //extract on a worker thread so the UI stays responsive
         RaiseProgress(string.Format(Program.GetLang("config_map_mappack_extracting"), 0, 0), 0);
         string zip = m_temp;
         string dest = m_dest;
         Thread worker = new Thread(delegate() {
            try {
               string root = ZipExtractor.GetCommonRoot(zip);
               string strip = (root != null && IsRootFolder(dest, root)) ? root : null;
               string packPath = (root == null || strip != null) ? dest : Path.Combine(dest, root);

               bool completed = ZipExtractor.Extract(zip, dest, strip, delegate(int done, int total) {
                  if (total > 0 && (done % 10 == 0 || done == total)) {
                     string status = string.Format(Program.GetLang("config_map_mappack_extracting"), done, total);
                     int percent = Math.Min(100, done * 100 / total);
                     SafeInvoke(delegate() { if (Busy) RaiseProgress(status, percent); });
                  }
                  return !m_cancel;
               });

               if (!packPath.EndsWith("\\"))
                  packPath += "\\";
               SafeInvoke(delegate() {
                  if (!completed)
                     Finish(null, null, true);
                  else if (!File.Exists(packPath + Program.MapIniFile))
                     Finish(null, new FileNotFoundException(string.Format(Program.GetLang("msg_mappack_download_notfound_text"), packPath, Program.MapIniFile)), false);
                  else
                     Finish(packPath, null, false);
               });
            } catch (Exception ex) {
               SafeInvoke(delegate() { Finish(null, ex, false); });
            } finally {
               DeleteTemp();
            }
         });
         worker.IsBackground = true;
         worker.Name = "MapPackExtract";
         worker.Start();
      }

      private void SafeInvoke(MethodInvoker action) {
         try {
            if (!m_owner.IsDisposed && m_owner.IsHandleCreated)
               m_owner.BeginInvoke(action);
         } catch (InvalidOperationException) { } //owner closed meanwhile
      }

      private void DeleteTemp() {
         try {
            if (m_temp != null && File.Exists(m_temp))
               File.Delete(m_temp);
         } catch { }
      }

      private void RaiseProgress(string status, int percent) {
         if (Progress != null)
            Progress(status, percent);
      }

      private void Finish(string packPath, Exception error, bool cancelled) {
         Busy = false;
         if (Completed != null)
            Completed(packPath, error, cancelled);
      }

      /// <summary>Formats an exception for the error message box.</summary>
      public static string Describe(Exception ex) {
         if (ex is FileNotFoundException)
            return ex.Message;
         string message = ex.Message;
         if (ex.InnerException != null)
            message += Environment.NewLine + ex.InnerException.Message;
         return string.Format(Program.GetLang("msg_mappack_download_error_text"), message);
      }

      /// <summary>
      /// Modal flow used at startup: asks for the folder, downloads with a progress window and
      /// returns the installed map pack folder (with trailing backslash), or null.
      /// </summary>
      public static string DownloadWithDialog(IWin32Window owner, string currentPackPath) {
         string dest = AskDestination(owner, currentPackPath);
         if (dest == null)
            return null;
         using (MapPackDownloadForm form = new MapPackDownloadForm(dest)) {
            form.ShowDialog(owner);
            return form.PackPath;
         }
      }
   }

   /// <summary>Small progress window for the startup download.</summary>
   internal class MapPackDownloadForm : Form {
      private readonly string m_dest;
      private readonly MapPackDownloader m_downloader;
      private readonly Label m_status;
      private readonly ProgressBar m_progress;
      private readonly Button m_cancel;

      public string PackPath { get; private set; }

      public MapPackDownloadForm(string dest) {
         m_dest = dest;
         Text = Program.GetLang("msg_mappack_download_confirm_title");
         FormBorderStyle = FormBorderStyle.FixedDialog;
         MaximizeBox = false;
         MinimizeBox = false;
         ShowInTaskbar = false;
         //center on screen: at startup the owner (map window) may not be visible/positioned yet
         StartPosition = FormStartPosition.CenterScreen;
         ClientSize = new Size(380, 100);
         Font = SystemFonts.MessageBoxFont;

         m_status = new Label();
         m_status.AutoEllipsis = true;
         m_status.SetBounds(12, 12, 356, 18);
         m_progress = new ProgressBar();
         m_progress.SetBounds(12, 36, 356, 18);
         m_cancel = new Button();
         m_cancel.Text = Program.GetLang("button_cancel");
         m_cancel.SetBounds(293, 66, 75, 23);
         m_cancel.Click += delegate { m_downloader.Cancel(); m_cancel.Enabled = false; };
         Controls.Add(m_status);
         Controls.Add(m_progress);
         Controls.Add(m_cancel);
         CancelButton = m_cancel;

         m_downloader = new MapPackDownloader(this);
         m_downloader.Progress += delegate(string status, int percent) {
            m_status.Text = status;
            if (percent < 0) {
               m_progress.Style = ProgressBarStyle.Marquee;
            } else {
               m_progress.Style = ProgressBarStyle.Continuous;
               m_progress.Value = percent;
            }
         };
         m_downloader.Completed += delegate(string packPath, Exception error, bool cancelled) {
            PackPath = packPath;
            if (error != null)
               MessageBox.Show(this, MapPackDownloader.Describe(error), Program.GetLang("msg_mappack_download_error_title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            DialogResult = packPath != null ? DialogResult.OK : DialogResult.Cancel;
            Close();
         };
      }

      protected override void OnShown(EventArgs e) {
         base.OnShown(e);
         m_downloader.Start(m_dest);
      }

      protected override void OnFormClosing(FormClosingEventArgs e) {
         //closing via X/Esc while busy: cancel and wait for the downloader to report back
         if (m_downloader.Busy) {
            e.Cancel = true;
            m_cancel.Enabled = false;
            m_downloader.Cancel();
            return;
         }
         base.OnFormClosing(e);
      }
   }
}
