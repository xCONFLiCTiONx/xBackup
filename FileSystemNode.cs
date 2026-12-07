using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;

namespace xBackup
{
    public class FileSystemNode : INotifyPropertyChanged
    {
        private static readonly SolidColorBrush FolderBrush = CreateFrozenBrush(220, 202, 170);
        private static readonly SolidColorBrush FileBrush = CreateFrozenBrush(212, 212, 212);
        private static readonly SolidColorBrush AutoExcludedBrush = CreateFrozenBrush(113, 113, 122);

        private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int StrCmpLogicalW(string psz1, string psz2);

        private bool? _isChecked = true;
        private bool _isExpanded = false;

        public string Name { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;
        public bool IsDirectory { get; set; }
        public bool IsAutoExcluded { get; private set; }
        public bool IsSelectable => !IsAutoExcluded;
        public string? StatusToolTip => IsAutoExcluded ? "Automatically excluded system or cache path" : null;
        public ObservableCollection<FileSystemNode> Children { get; set; } = new ObservableCollection<FileSystemNode>();
        public FileSystemNode? Parent { get; set; }

        public bool? IsChecked
        {
            get => _isChecked;
            set => SetIsChecked(value, true, true);
        }

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded != value)
                {
                    _isExpanded = value;
                    OnPropertyChanged(nameof(IsExpanded));
                    if (_isExpanded && IsDirectory)
                    {
                        LoadChildren();
                    }
                }
            }
        }

        public Brush ForegroundBrush => IsAutoExcluded ? AutoExcludedBrush : (IsDirectory ? FolderBrush : FileBrush);

        public void SetIsChecked(bool? value, bool updateChildren, bool updateParent)
        {
            if (IsAutoExcluded)
            {
                if (_isChecked != false)
                {
                    _isChecked = false;
                    OnPropertyChanged(nameof(IsChecked));
                }
                return;
            }

            if (_isChecked == value) return;
            _isChecked = value;
            OnPropertyChanged(nameof(IsChecked));

            if (updateChildren && _isChecked.HasValue && IsDirectory)
            {
                foreach (var child in Children)
                {
                    if (child.Name != "Loading..." && !child.IsAutoExcluded)
                    {
                        child.SetIsChecked(_isChecked, true, false);
                    }
                }
            }

            if (updateParent && Parent != null)
            {
                Parent.VerifyCheckState();
            }
        }

        public void VerifyCheckState()
        {
            // If children are not loaded yet or the folder is empty, don't attempt to calculate state from them.
            // This prevents folders with Access Denied or empty directories from flipping to Indeterminate/Unchecked.
            if (Children.Count == 0 || (Children.Count == 1 && Children[0].Name == "Loading...")) return;

            bool? state = null;
            bool first = true;
            foreach (var child in Children)
            {
                // Auto-excluded system/cache entries (e.g. $RECYCLE.BIN, bin, obj) do not downgrade
                // an otherwise fully selected parent folder to partial/indeterminate.
                if (child.Name == "Loading..." || child.IsAutoExcluded) continue;

                if (first)
                {
                    state = child.IsChecked;
                    first = false;
                }
                else if (state != child.IsChecked)
                {
                    state = null;
                    break;
                }
            }

            if (!first)
            {
                SetIsChecked(state, false, true);
            }
        }

        public void LoadChildren()
        {
            if (!IsDirectory) return;
            if (Children.Count == 1 && Children[0].Name == "Loading...")
            {
                Children.Clear();
                try
                {
                    DirectoryInfo di = new DirectoryInfo(FullPath);

                    // Load Directories (Windows Explorer natural sort, folders first)
                    var dirs = di.GetDirectories();
                    Array.Sort(dirs, (a, b) => StrCmpLogicalW(a.Name, b.Name));
                    foreach (var dirInfo in dirs)
                    {
                        var child = new FileSystemNode
                        {
                            Name = dirInfo.Name,
                            FullPath = dirInfo.FullName,
                            IsDirectory = true,
                            Parent = this
                        };
                        child.InitializeState();
                        if (HasSubItems(dirInfo.FullName))
                        {
                            child.Children.Add(new FileSystemNode { Name = "Loading..." });
                        }
                        Children.Add(child);
                    }

                    // Load Files (Windows Explorer natural sort, files below folders)
                    var files = di.GetFiles();
                    Array.Sort(files, (a, b) => StrCmpLogicalW(a.Name, b.Name));
                    foreach (var fileInfo in files)
                    {
                        var child = new FileSystemNode
                        {
                            Name = fileInfo.Name,
                            FullPath = fileInfo.FullName,
                            IsDirectory = false,
                            Parent = this
                        };
                        child.InitializeState();
                        Children.Add(child);
                    }
                }
                catch { }

                VerifyCheckState();
            }
        }

        private bool HasSubItems(string path)
        {
            try
            {
                using (var enumerator = Directory.EnumerateFileSystemEntries(path).GetEnumerator())
                {
                    return enumerator.MoveNext();
                }
            }
            catch { return false; }
        }

        public void InitializeState()
        {
            // 1. Default system/cache exclusions (always excluded automatically)
            if (GlobalExclusions.IsDefaultExcluded(FullPath, IsDirectory))
            {
                IsAutoExcluded = true;
                _isChecked = false;
                return;
            }

            // 2. If parent is explicitly fully checked or fully unchecked (including unsaved UI toggles),
            // inherit directly so newly created files/folders under a fully selected parent are included.
            if (Parent != null)
            {
                if (Parent.IsChecked == true)
                {
                    _isChecked = true;
                    return;
                }
                if (Parent.IsChecked == false)
                {
                    _isChecked = false;
                    return;
                }
            }

            // 3. Drive roots and children of partially selected (indeterminate) parents:
            // consult smart IncludedPaths scope state.
            if (GlobalExclusions.IsPathIncluded(FullPath))
            {
                _isChecked = true;
            }
            else if (IsDirectory && GlobalExclusions.HasIncludedChildren(FullPath))
            {
                _isChecked = null;
            }
            else
            {
                _isChecked = false;
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
