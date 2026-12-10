// Icon converter utility - converts PNG to ICO format for Windows applications
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.IO;

class IconConverter
{
    [DllImport("gdi32.dll", SetLastError = true)]
    static extern bool DeleteObject(IntPtr hObject);

    static void Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: IconConverter.exe <input.png> <output.ico>");
            Environment.Exit(1);
        }

        string inputPath = args[0];
        string outputPath = args[1];

        if (!File.Exists(inputPath))
        {
            Console.Error.WriteLine("Error: Input file not found: " + inputPath);
            Environment.Exit(1);
        }

        using (Bitmap original = new Bitmap(inputPath))
        {
            // Create ICO file with standard sizes
            int[] sizes = new int[] { 16, 32, 48, 256 };

            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter writer = new BinaryWriter(ms))
            {
                // ICO header: reserved(2) + type(2) + count(2)
                writer.Write((ushort)0);           // Reserved
                writer.Write((ushort)1);           // Type: 1 = ICO
                writer.Write((ushort)sizes.Length); // Number of images

                // Calculate offsets for image data
                int headerSize = 6 + (sizes.Length * 16);
                int[] offsets = new int[sizes.Length];

                for (int i = 0; i < sizes.Length; i++)
                {
                    offsets[i] = headerSize;
                    // BMP data + BITMAPINFOHEADER + AND mask
                    headerSize += (sizes[i] * sizes[i] * 4) + 40 + ((sizes[i] + 31) / 32) * 4 * sizes[i];
                }

                // Write directory entries
                for (int i = 0; i < sizes.Length; i++)
                {
                    writer.Write((byte)(sizes[i] == 256 ? 0 : sizes[i]));  // Width (0 = 256)
                    writer.Write((byte)(sizes[i] == 256 ? 0 : sizes[i]));  // Height (0 = 256)
                    writer.Write((byte)0);  // Color count
                    writer.Write((byte)0);  // Reserved
                    writer.Write((ushort)0);  // Color planes
                    writer.Write((ushort)32);  // Bits per pixel
                    writer.Write((uint)(sizes[i] * sizes[i] * 4 + 40 + ((sizes[i] + 31) / 32) * 4 * sizes[i]));  // Size of image data
                    writer.Write((uint)offsets[i]);  // Offset to image data
                }

                // Write image data for each size
                for (int i = 0; i < sizes.Length; i++)
                {
                    int size = sizes[i];
                    using (Bitmap resized = new Bitmap(original, new Size(size, size)))
                    using (Bitmap bmp = new Bitmap(resized))
                    {
                        // BITMAPINFOHEADER (40 bytes)
                        writer.Write((uint)40);  // Header size
                        writer.Write((int)size);  // Width
                        writer.Write((int)size * 2);  // Height (doubled for XOR + AND mask)
                        writer.Write((ushort)1);  // Planes
                        writer.Write((ushort)32);  // Bits per pixel
                        writer.Write((uint)0);  // Compression
                        writer.Write((uint)(size * size * 4));  // Image size
                        writer.Write((int)0);  // X pixels per meter
                        writer.Write((int)0);  // Y pixels per meter
                        writer.Write((uint)0);  // Colors used
                        writer.Write((uint)0);  // Important colors

                        // Write pixel data (bottom-up, BGRA format)
                        for (int y = size - 1; y >= 0; y--)
                        {
                            for (int x = 0; x < size; x++)
                            {
                                Color c = bmp.GetPixel(x, y);
                                writer.Write(c.B);
                                writer.Write(c.G);
                                writer.Write(c.R);
                                writer.Write(c.A);
                            }
                        }

                        // Write AND mask (1 bit per pixel, padded to 32-bit boundaries)
                        int maskRowBytes = ((size + 31) / 32) * 4;
                        byte[] maskRow = new byte[maskRowBytes];
                        for (int y = 0; y < size; y++)
                        {
                            Array.Clear(maskRow, 0, maskRow.Length);
                            writer.Write(maskRow);
                        }
                    }
                }

                File.WriteAllBytes(outputPath, ms.ToArray());
            }
        }

        Console.WriteLine("Icon saved to " + outputPath);
    }
}