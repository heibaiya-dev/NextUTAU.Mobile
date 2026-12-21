using System;
using System.Collections.Generic;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace OpenUtauMobile.Controls
{
    public static class TextLayoutCache
    {
        private const int Capacity = 2048;
        private readonly record struct Key(string Text, IBrush Brush, double Size, bool Bold);
        private static readonly Dictionary<Key, LinkedListNode<(Key Key, TextLayout Layout)>> Cache = [];
        private static readonly LinkedList<(Key Key, TextLayout Layout)> Recent = new();

        /// <summary>释放由界面线程持有的文字排版。</summary>
        public static void Clear()
        {
            foreach (var entry in Recent) entry.Layout.Dispose();
            Recent.Clear();
            Cache.Clear();
        }

        /// <summary>滚动时用值类型键查询最近使用的排版，限制长工程和连续缩放的内存占用。</summary>
        public static TextLayout Get(string text, IBrush brush, double fontSize, bool bold = false)
        {
            Key key = new(text, brush, fontSize, bold);
            if (Cache.TryGetValue(key, out LinkedListNode<(Key Key, TextLayout Layout)>? node))
            {
                if (node != Recent.First)
                {
                    Recent.Remove(node);
                    Recent.AddFirst(node);
                }
                return node.Value.Layout;
            }

            FontWeight fontWeight = bold ? FontWeight.Bold : FontWeight.Normal;
            TextLayout textLayout = new(
                text,
                new Typeface(FontFamily.Default, weight: fontWeight),
                fontSize,
                brush,
                TextAlignment.Left,
                TextWrapping.NoWrap);
            if (Recent.Count == Capacity)
            {
                node = Recent.Last!;
                Recent.RemoveLast();
                Cache.Remove(node.Value.Key);
                node.Value.Layout.Dispose();
                node.Value = (key, textLayout);
                Recent.AddFirst(node);
            }
            else
            {
                node = Recent.AddFirst((key, textLayout));
            }
            Cache.Add(key, node);
            return textLayout;
        }
    }
}
