using System;
using System.ComponentModel;
using Windows.Storage;
using Windows.UI.Xaml.Media.Imaging;

namespace LumiaRecPro.Models
{
    public sealed class RecordingItem : INotifyPropertyChanged
    {
        private string _displayName;
        private BitmapImage _thumbnail;
        private string _durationText;
        private string _resolutionText;
        private string _sizeText;
        private string _dateText;

        public event PropertyChangedEventHandler PropertyChanged;

        public StorageFile File { get; set; }
        public string FileName { get; set; }
        public TimeSpan Duration { get; set; }
        public uint Width { get; set; }
        public uint Height { get; set; }
        public ulong SizeBytes { get; set; }

        public string DisplayName
        {
            get { return _displayName; }
            set
            {
                if (_displayName != value)
                {
                    _displayName = value;
                    RaisePropertyChanged("DisplayName");
                }
            }
        }

        public string DurationText
        {
            get { return _durationText; }
            set
            {
                if (_durationText != value)
                {
                    _durationText = value;
                    RaisePropertyChanged("DurationText");
                }
            }
        }

        public string ResolutionText
        {
            get { return _resolutionText; }
            set
            {
                if (_resolutionText != value)
                {
                    _resolutionText = value;
                    RaisePropertyChanged("ResolutionText");
                }
            }
        }

        public string SizeText
        {
            get { return _sizeText; }
            set
            {
                if (_sizeText != value)
                {
                    _sizeText = value;
                    RaisePropertyChanged("SizeText");
                }
            }
        }

        public string DateText
        {
            get { return _dateText; }
            set
            {
                if (_dateText != value)
                {
                    _dateText = value;
                    RaisePropertyChanged("DateText");
                }
            }
        }

        public BitmapImage Thumbnail
        {
            get { return _thumbnail; }
            set
            {
                if (_thumbnail != value)
                {
                    _thumbnail = value;
                    RaisePropertyChanged("Thumbnail");
                }
            }
        }

        public string MetaLine
        {
            get
            {
                return string.Format("{0} • {1} • {2}", ResolutionText, SizeText, DateText);
            }
        }

        private void RaisePropertyChanged(string propertyName)
        {
            var handler = PropertyChanged;
            if (handler != null)
            {
                handler(this, new PropertyChangedEventArgs(propertyName));
            }
        }
    }
}
