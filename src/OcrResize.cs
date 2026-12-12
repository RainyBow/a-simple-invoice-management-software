using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

internal static class OcrResize
{
    // Bicubic interpolation with clamped sample windows keeps small printed strokes crisp.
    public static Bitmap Enlarge(Bitmap source, int width, int height, int padding)
    {
        int sourceStride;
        byte[] pixels = ReadPixels(source, out sourceStride);
        var horizontal = new byte[width * source.Height * 3];
        for (int x = 0; x < width; x++)
        {
            Axis axis = new Axis(x, source.Width, width);
            for (int y = 0; y < source.Height; y++)
                for (int channel = 0; channel < 3; channel++)
                    horizontal[(y * width + x) * 3 + channel] = axis.Sample(pixels, y * sourceStride + channel, 3);
        }

        var output = new Bitmap(width + padding * 2, height + padding * 2, PixelFormat.Format24bppRgb);
        BitmapData destination = output.LockBits(new Rectangle(Point.Empty, output.Size), ImageLockMode.WriteOnly, output.PixelFormat);
        try
        {
            int stride = Math.Abs(destination.Stride);
            var row = new byte[stride];
            for (int y = 0; y < output.Height; y++)
            {
                for (int i = 0; i < row.Length; i++) row[i] = 255;
                if (y >= padding && y < padding + height)
                {
                    Axis axis = new Axis(y - padding, source.Height, height);
                    for (int i = 0; i < width * 3; i++)
                        row[padding * 3 + i] = axis.Sample(horizontal, i, width * 3);
                }
                Marshal.Copy(row, 0, IntPtr.Add(destination.Scan0, y * destination.Stride), stride);
            }
        }
        finally { output.UnlockBits(destination); }
        return output;
    }

    private static byte[] ReadPixels(Bitmap source, out int stride)
    {
        BitmapData data = source.LockBits(new Rectangle(Point.Empty, source.Size), ImageLockMode.ReadOnly, source.PixelFormat);
        try
        {
            stride = Math.Abs(data.Stride);
            var pixels = new byte[stride * source.Height];
            for (int y = 0; y < source.Height; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * stride, stride);
            return pixels;
        }
        finally { source.UnlockBits(data); }
    }

    private sealed class Axis
    {
        private readonly int start;
        private readonly double[] weights;

        public Axis(int position, int source, int destination)
        {
            double center = (position + 0.5) * source / destination - 0.5;
            start = Math.Max(0, (int)Math.Floor(center) - 1);
            int end = Math.Min(source - 1, (int)Math.Floor(center) + 2);
            weights = new double[end - start + 1];
            double total = 0;
            for (int i = 0; i < weights.Length; i++)
            {
                double distance = Math.Abs(center - start - i);
                double square = distance * distance;
                double cube = square * distance;
                weights[i] = distance <= 1 ? 1.5 * cube - 2.5 * square + 1 : -0.5 * cube + 2.5 * square - 4 * distance + 2;
                total += weights[i];
            }
            for (int i = 0; i < weights.Length; i++) weights[i] /= total;
        }

        public byte Sample(byte[] pixels, int offset, int stride)
        {
            double value = 0;
            for (int i = 0; i < weights.Length; i++)
                value += pixels[offset + (start + i) * stride] * weights[i];
            return (byte)Math.Min(255, Math.Max(0, (int)(value + 0.5)));
        }
    }
}
