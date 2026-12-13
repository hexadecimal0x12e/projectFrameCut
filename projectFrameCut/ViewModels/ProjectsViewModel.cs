using Microsoft.Maui.Handlers;
using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace projectFrameCut.ViewModels
{
#if WINDOWS
    [WinRT.GeneratedBindableCustomProperty()]
#endif
    public partial class ProjectsViewModel : INotifyPropertyChanged
    {
        public string _name = "unknown";
        public DateTime? _lastChanged;
        public string _thumbPath = string.Empty;
        public string _projectPath = string.Empty;
        internal string ProjectId { get; set; } = string.Empty;
        internal RemoteSource? RemoteSource { get; init; }
        internal bool IsCreateButton => RemoteSource is null && _name == "!!CreateButton!!";
        private ImageSource? _thumbImage;
        private bool _thumbImageLoaded;

        public ProjectsViewModel(string name, DateTime? lastChanged, string thumbPath)
        {
            _name = name ?? throw new ArgumentNullException(nameof(name));
            _lastChanged = lastChanged;
            _thumbPath = thumbPath ?? throw new ArgumentNullException(nameof(thumbPath));
        }

        public ProjectsViewModel()
        {
        }

        public string Name
        {
            get => IsCreateButton ? Localized.HomePage_CreateAProject : _name;
        }

        public string LastChangedDisplay
        {
            get =>
                IsCreateButton ?
#if WINDOWS || MACCATALYST
                Localized.HomePage_CreateAProject_Hint
#else
                Localized.HomePage_CreateAProject_Hint_Tap
#endif
                : _lastChanged is null ? Localized.HomePage_GoDraft_DraftBroken_InvaildInfoTitle :
                DateTime.Now.Ticks - _lastChanged.Value.Ticks >= 0 ?
                TimeSpan.FromTicks(DateTime.Now.Ticks - _lastChanged.Value.Ticks) switch
                {
                    var t when t.TotalHours < 2 => Localized.HomePage_LastChangedOnMinutes(t.Minutes),
                    var t when t.TotalHours < 48 => Localized.HomePage_LastChangedOnHours((int)t.TotalHours),
                    var t when t.TotalDays < 14 => Localized.HomePage_LastChangedOnDays((int)t.TotalDays),
                    _ => Localized.HomePage_LastChangedOnExactTimeSpan(_lastChanged.Value)
                }
                : Localized.HomePage_LastChangedOnFuture;
        }


        public ImageSource? ThumbImage
        {
            get
            {
                if (_thumbPath == "!!CreateButton!!")
                {
                    return ImageHelper.LoadFromAsset("icon_add_png");
                }
                if (_thumbImageLoaded)
                {
                    return _thumbImage;
                }

                _thumbImageLoaded = true;
                try
                {
                    if (!File.Exists(_thumbPath) || new FileInfo(_thumbPath).Length <= 16)
                    {
                        return null;
                    }

                    byte[] data = File.ReadAllBytes(_thumbPath);
                    return _thumbImage = ImageSource.FromStream(() => new MemoryStream(data, writable: false));
                }
                catch (Exception ex)
                {
                    Logger.Log(ex, $"Get project thumbnail {_thumbPath}", this);
                    return null;
                }
            }
        }

        public void SetThumbnail(byte[] data)
        {
            _thumbImage = ImageSource.FromStream(() => new MemoryStream(data, writable: false));
            _thumbImageLoaded = true;
            OnPropertyChanged(nameof(ThumbImage));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected bool SetProperty<T>(ref T backingField, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(backingField, value)) return false;
            backingField = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
