using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TraceLog;
using Translations;
using XDM.Core.Clients.Http;
using XDM.Core.Downloader;
using XDM.Core.Downloader.Progressive.SingleHttp;
using XDM.Core.Util;

namespace XDM.Core.UI
{
    public class NewDownloadDialogUIController
    {
        private const int UrlProbeDelayMs = 450;
        private const int UrlProbeTimeoutSeconds = 15;

        private sealed class DownloadDialogState
        {
            public string BaseFileName = string.Empty;
            public string AutoFileName = string.Empty;
            public CancellationTokenSource? UrlProbeCts;
            public bool Closed;
        }

        public static void CreateAndShowDialog(INewDownloadDialog window, Message? message = null,
            Action? destroyCallback = null)
        {
            var state = new DownloadDialogState();
            window.DestroyEvent += (_, _) =>
            {
                state.Closed = true;
                CancelProbe(state);
                destroyCallback?.Invoke();
            };

            window.SetFolderValues(CommonUtils.GetFolderValues());
            if (Config.Instance.FolderSelectionMode == FolderSelectionMode.Auto)
            {
                window.SeletedFolderIndex = 0;
            }
            else
            {
                var index = CommonUtils.GetFolderValues().ToList().IndexOf(Config.Instance.UserSelectedDownloadFolder);
                if (index > 1)
                {
                    window.SeletedFolderIndex = index;
                }
                else
                {
                    Config.Instance.FolderSelectionMode = FolderSelectionMode.Auto;
                    window.SeletedFolderIndex = 0;
                }
            }

            var messageFileName = message != null ? GetFileNameFromMessage(message) : null;

            if (message != null)
            {
                window.Url = message.Url;
                var fileName = messageFileName
                    ?? FileHelper.SanitizeFileName(FileHelper.GetFileName(new Uri(message.Url)));
                SetAutoFileName(window, state, fileName ?? string.Empty, true);

                var contentLength = 0L;
                var header = message.GetResponseHeaderFirstValue("Content-Length");
                if (!string.IsNullOrEmpty(header))
                {
                    try
                    {
                        contentLength = Int64.Parse(header);
                    }
                    catch { }
                }
                window.SetFileSizeText(contentLength > 0 ? FormattingHelper.FormatSize(contentLength) : "---");
            }
            else
            {
                var url = ApplicationContext.Application.GetUrlFromClipboard();
                if (!string.IsNullOrEmpty(url))
                {
                    window.Url = url;
                    var fileName = FileHelper.SanitizeFileName(FileHelper.GetFileName(new Uri(url)));
                    SetAutoFileName(window, state, fileName ?? string.Empty, true);
                }
            }

            window.UrlChangedEvent += (sender, args) =>
            {
                if (!Helpers.IsUriValid(window.Url))
                {
                    CancelProbe(state);
                    return;
                }
                var baseName = FileHelper.SanitizeFileName(FileHelper.GetFileName(new Uri(window.Url)));
                SetAutoFileName(window, state, baseName ?? string.Empty, true);
                ScheduleUrlProbe(window, state, message);
            };

            window.FileBrowsedEvent += CommonUtils.OnFileBrowsed;
            window.DropdownSelectionChangedEvent += CommonUtils.OnDropdownSelectionChanged;
            window.FileBrowsedEvent += (_, _) => RefreshUniqueFileName(window, state);
            window.DropdownSelectionChangedEvent += (_, _) => RefreshUniqueFileName(window, state);

            // Probe the URL right away for the common case where a server sends a
            // Content-Disposition filename, unless the browser message already
            // carried one.
            if (!string.IsNullOrEmpty(window.Url) && Helpers.IsUriValid(window.Url)
                && messageFileName == null)
            {
                ScheduleUrlProbe(window, state, message);
            }

            window.UrlBlockedEvent += (sender, args) =>
            {
                if (Helpers.IsUriValid(window.Url))
                {
                    var url = new Uri(window.Url);
                    var blockedHost = new List<string>();
                    blockedHost.AddRange(Config.Instance.BlockedHosts);
                    blockedHost.Add(url.Host);
                    Config.Instance.BlockedHosts = blockedHost.ToArray();
                    Config.SaveConfig();
                    ApplicationContext.BroadcastConfigChange();
                    window.DisposeWindow();
                }
            };

            window.DownloadClicked += (a, b) =>
            {
                OnDownloadClicked(window, state.AutoFileName, CommonUtils.SelectedFolderFromIndex(window.SeletedFolderIndex), message, true);
            };

            window.DownloadLaterClicked += (a, b) =>
            {
                OnDownloadClicked(window, state.AutoFileName, CommonUtils.SelectedFolderFromIndex(window.SeletedFolderIndex), message, false, b.QueueId);
            };

            window.QueueSchedulerClicked += (s, e) =>
            {
                ApplicationContext.Application.ShowQueueWindow(s);
            };

            window.ShowWindow();
        }

        private static string? GetFileNameFromMessage(Message message)
        {
            if (!string.IsNullOrEmpty(message.File))
            {
                return FileHelper.SanitizeFileName(message.File);
            }
            var disposition = message.GetResponseHeaderFirstValue("Content-Disposition")
                ?? message.GetResponseHeaderFirstValue("content-disposition");
            if (!string.IsNullOrEmpty(disposition))
            {
                var name = WebRequestExtensions.GetContentDispositionFileName(disposition);
                if (!string.IsNullOrEmpty(name))
                {
                    return FileHelper.SanitizeFileName(name);
                }
            }
            return null;
        }

        private static string GetDownloadFolder(INewDownloadDialog window, string fileName)
        {
            var folder = CommonUtils.SelectedFolderFromIndex(window.SeletedFolderIndex);
            if (string.IsNullOrEmpty(folder))
            {
                folder = FileHelper.GetDownloadFolderByFileName(fileName);
            }
            if (string.IsNullOrEmpty(folder))
            {
                folder = Config.Instance.DefaultDownloadFolder;
            }
            return folder ?? string.Empty;
        }

        private static string MakeUniqueFileName(INewDownloadDialog window, string fileName)
        {
            try
            {
                fileName = FileHelper.SanitizeFileName(fileName) ?? string.Empty;
                if (string.IsNullOrEmpty(fileName))
                {
                    return fileName;
                }
                if (Config.Instance.FileConflictResolution != FileConflictResolution.AutoRename)
                {
                    return fileName;
                }
                return FileHelper.GetUniqueFileName(fileName, GetDownloadFolder(window, fileName));
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Failed to make file name unique");
                return fileName;
            }
        }

        private static void SetAutoFileName(INewDownloadDialog window, DownloadDialogState state,
            string baseName, bool force)
        {
            if (string.IsNullOrEmpty(baseName))
            {
                return;
            }
            if (!force && !string.IsNullOrEmpty(window.SelectedFileName)
                && !string.Equals(window.SelectedFileName, state.AutoFileName, StringComparison.Ordinal))
            {
                // The user already edited the auto-filled name; keep their text.
                return;
            }
            var unique = MakeUniqueFileName(window, baseName);
            state.BaseFileName = baseName;
            state.AutoFileName = unique;
            if (!string.Equals(window.SelectedFileName, unique, StringComparison.Ordinal))
            {
                window.SelectedFileName = unique;
            }
        }

        private static void RefreshUniqueFileName(INewDownloadDialog window, DownloadDialogState state)
        {
            if (state.Closed || string.IsNullOrEmpty(state.BaseFileName))
            {
                return;
            }
            if (!string.Equals(window.SelectedFileName, state.AutoFileName, StringComparison.Ordinal))
            {
                // Never overwrite a name the user typed.
                return;
            }
            var unique = MakeUniqueFileName(window, state.BaseFileName);
            state.AutoFileName = unique;
            if (!string.Equals(window.SelectedFileName, unique, StringComparison.Ordinal))
            {
                window.SelectedFileName = unique;
            }
        }

        private static void CancelProbe(DownloadDialogState state)
        {
            try
            {
                state.UrlProbeCts?.Cancel();
            }
            catch { }
        }

        private static void ScheduleUrlProbe(INewDownloadDialog window, DownloadDialogState state,
            Message? message)
        {
            CancelProbe(state);
            var cts = new CancellationTokenSource();
            state.UrlProbeCts = cts;
            var url = window.Url;
            var proxy = window.Proxy ?? Config.Instance.Proxy;
            var authentication = window.Authentication;

            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(UrlProbeDelayMs, cts.Token).ConfigureAwait(false);
                    if (cts.IsCancellationRequested)
                    {
                        return;
                    }
                    var serverName = ProbeServerFileName(url, message, authentication, proxy, cts.Token);
                    if (string.IsNullOrEmpty(serverName))
                    {
                        return;
                    }
                    window.Invoke(() =>
                    {
                        try
                        {
                            if (state.Closed || cts.IsCancellationRequested)
                            {
                                return;
                            }
                            if (!string.Equals(window.Url, url, StringComparison.Ordinal))
                            {
                                return;
                            }
                            SetAutoFileName(window, state, serverName!, false);
                        }
                        catch (Exception ex)
                        {
                            Log.Debug(ex, "Failed to apply probed file name");
                        }
                    });
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Log.Debug(ex, "Failed to probe file name for " + url);
                }
            });
        }

        private static string? ProbeServerFileName(string url, Message? message,
            AuthenticationInfo? authentication, ProxyInfo? proxy, CancellationToken cancellationToken)
        {
            try
            {
                if (!Helpers.IsUriValid(url))
                {
                    return null;
                }
                using var client = HttpClientFactory.NewHttpClient(proxy);
                client.Timeout = TimeSpan.FromSeconds(UrlProbeTimeoutSeconds);
                var request = client.CreateGetRequest(new Uri(url),
                    message?.RequestHeaders, message?.Cookies, authentication);
                using var registration = cancellationToken.Register(() =>
                {
                    try
                    {
                        request.Abort();
                    }
                    catch { }
                });
                using var response = client.Send(request);
                if (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }
                var name = response.ContentDispositionFileName;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    return FileHelper.SanitizeFileName(name);
                }
                return null;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Failed to probe server file name");
                return null;
            }
        }

        private static void OnDownloadClicked(INewDownloadDialog window,
            string fileName, string? selectedFolder, Message? message, bool startImmediately, string? queueId = null)
        {
            if (!Helpers.IsUriValid(window.Url))
            {
                window.ShowMessageBox(TextResource.GetText("MSG_INVALID_URL"));
                return;
            }
            if (string.IsNullOrEmpty(window.SelectedFileName))
            {
                window.ShowMessageBox(TextResource.GetText("MSG_NO_FILE"));
                return;
            }

            var userEditedName = !string.Equals(window.SelectedFileName, fileName, StringComparison.Ordinal);
            var selectedFileName = FileHelper.SanitizeFileName(window.SelectedFileName) ?? string.Empty;
            if (string.IsNullOrEmpty(selectedFileName))
            {
                window.ShowMessageBox(TextResource.GetText("MSG_NO_FILE"));
                return;
            }

            if (Config.Instance.FileConflictResolution == FileConflictResolution.AutoRename)
            {
                var folder = selectedFolder;
                if (string.IsNullOrEmpty(folder))
                {
                    folder = FileHelper.GetDownloadFolderByFileName(selectedFileName);
                }
                if (!string.IsNullOrEmpty(folder))
                {
                    selectedFileName = FileHelper.GetUniqueFileName(selectedFileName, folder);
                }
            }

            var contentLength = 0L;
            var header = message?.GetResponseHeaderFirstValue("Content-Length") ?? message?.GetResponseHeaderFirstValue("content-length");
            if (!string.IsNullOrEmpty(header))
            {
                try
                {
                    contentLength = Int64.Parse(header);
                }
                catch { }
            }

            ApplicationContext.CoreService.StartDownload(
                new SingleSourceHTTPDownloadInfo
                {
                    Uri = window.Url,
                    Headers = message?.RequestHeaders,
                    Cookies = message?.Cookies,
                    ContentLength = contentLength
                },
                selectedFileName,
                userEditedName ? FileNameFetchMode.None : FileNameFetchMode.FileNameAndExtension,
                selectedFolder,
                startImmediately,
                window.Authentication, window.Proxy ?? Config.Instance.Proxy, queueId, false);

            window.DisposeWindow();
        }
    }
}
