using Carina.PixelViewer.Native;
using CarinaStudio;
using CarinaStudio.AppSuite;
using CarinaStudio.Collections;
using CarinaStudio.MacOS.CoreGraphics;
using CarinaStudio.Threading;
using CarinaStudio.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SkiaSharp;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
// ReSharper disable AccessToDisposedClosure

namespace Carina.PixelViewer.Media
{
    /// <summary>
    /// RGB color space.
    /// </summary>
    class ColorSpace : IEquatable<ColorSpace>, INotifyPropertyChanged
    {
        /// <summary>
        /// Convert RGB color between color spaces.
        /// </summary>
        public abstract class Converter
        {
            /// <summary>
            /// Initialize new <see cref="Converter"/> instance.
            /// </summary>
            /// <param name="srcColorSpace">Source color space.</param>
            /// <param name="skipSrcNumericalTransfer">Skip numerical transfer from source color space.</param>
            /// <param name="destColorSpace">Target color space.</param>
            /// <param name="skipDestNumericalTransfer">Skip numerical transfer to target color space.</param>
            protected Converter(ColorSpace srcColorSpace, bool skipSrcNumericalTransfer, ColorSpace destColorSpace, bool skipDestNumericalTransfer)
            {
                this.Source = srcColorSpace;
                this.Destination = destColorSpace;
                this.SkipSourceNumericalTransfer = skipSrcNumericalTransfer;
                this.SkipDestinationNumericalTransfer = skipDestNumericalTransfer;
            }

            /// <summary>
            /// Convert 8-bit RGB color.
            /// </summary>
            /// <param name="r">R.</param>
            /// <param name="g">G.</param>
            /// <param name="b">B.</param>
            /// <returns>Converted normalized RGB color.</returns>
            public abstract (byte, byte, byte) Convert(byte r, byte g, byte b);

            /// <summary>
            /// Convert 16-bit RGB color.
            /// </summary>
            /// <param name="r">R.</param>
            /// <param name="g">G.</param>
            /// <param name="b">B.</param>
            /// <returns>Converted normalized RGB color.</returns>
            public abstract (ushort, ushort, ushort) Convert(ushort r, ushort g, ushort b);

            /// <summary>
            /// Convert RGB color.
            /// </summary>
            /// <param name="r">Normalized R.</param>
            /// <param name="g">Normalized G.</param>
            /// <param name="b">Normalized B.</param>
            /// <returns>Converted normalized RGB color.</returns>
            public abstract (double, double, double) Convert(double r, double g, double b);
            
            /// <summary>
            /// Get destination color space.
            /// </summary>
            public ColorSpace Destination { get; }

            /// <summary>
            /// Check whether source and destination color spaces are identical or not.
            /// </summary>
            public virtual bool IsIdentical => false;

            /// <summary>
            /// Check whether conversion has been accelerated by using SIMD or not.
            /// </summary>
            public virtual bool IsSimdAccelerated => false;

            /// <summary>
            /// Check whether numerical transfer should be skipped on destination color space or not.
            /// </summary>
            public bool SkipDestinationNumericalTransfer { get; }
            
            /// <summary>
            /// Check whether numerical transfer should be skipped on source color space or not.
            /// </summary>
            public bool SkipSourceNumericalTransfer { get; }
            
            /// <summary>
            /// Get source color space.
            /// </summary>
            public ColorSpace Source { get; }
        }


        // Default implementation of Converter.
        class DefaultConverter : Converter
        {
            // Fields.
            readonly Func<long, long> destNumericalTransferFromLinear;
            readonly long[] matrix;
            readonly Func<long, long> srcNumericalTransferToLinear;
            
            // Constructor.
            public DefaultConverter(ColorSpace srcColorSpace, bool skipSrcNumericalTransfer, ColorSpace destColorSpace, bool skipDestNumericalTransfer) : base(srcColorSpace, skipSrcNumericalTransfer, destColorSpace, skipDestNumericalTransfer)
            {
                var m1 = srcColorSpace.skiaColorSpaceXyz;
                var m2 = destColorSpace.skiaColorSpaceXyz.Invert();
                this.matrix = Quantize(SKColorSpaceXyz.Concat(m2, m1));
                this.srcNumericalTransferToLinear = srcColorSpace.NumericalTransferToLinear;
                this.destNumericalTransferFromLinear = destColorSpace.NumericalTransferFromLinear;
            }
            
            /// <inheritdoc/>
            public override (byte, byte, byte) Convert(byte r, byte g, byte b)
            {
                var qR = Quantize(r);
                var qG = Quantize(g);
                var qB = Quantize(b);
                if (!this.SkipSourceNumericalTransfer)
                {
                    var transfer = this.srcNumericalTransferToLinear;
                    qR = transfer(qR);
                    qG = transfer(qG);
                    qB = transfer(qB);
                }
                var m = this.matrix;
                var sR = qR;
                var sG = qG;
                var sB = qB;
                qR = Clip((m[0] * sR + m[1] * sG + m[2] * sB) >> QuantizationBits);
                qG = Clip((m[3] * sR + m[4] * sG + m[5] * sB) >> QuantizationBits);
                qB = Clip((m[6] * sR + m[7] * sG + m[8] * sB) >> QuantizationBits);
                if (!this.SkipDestinationNumericalTransfer)
                {
                    var transfer = this.destNumericalTransferFromLinear;
                    qR = transfer(qR);
                    qG = transfer(qG);
                    qB = transfer(qB);
                }
                return (DequantizeTo8Bit(qR), DequantizeTo8Bit(qG), DequantizeTo8Bit(qB));
            }
            
            /// <inheritdoc/>
            public override (ushort, ushort, ushort) Convert(ushort r, ushort g, ushort b)
            {
                var qR = Quantize(r);
                var qG = Quantize(g);
                var qB = Quantize(b);
                if (!this.SkipSourceNumericalTransfer)
                {
                    var transfer = this.srcNumericalTransferToLinear;
                    qR = transfer(qR);
                    qG = transfer(qG);
                    qB = transfer(qB);
                }
                var m = this.matrix;
                var sR = qR;
                var sG = qG;
                var sB = qB;
                qR = Clip((m[0] * sR + m[1] * sG + m[2] * sB) >> QuantizationBits);
                qG = Clip((m[3] * sR + m[4] * sG + m[5] * sB) >> QuantizationBits);
                qB = Clip((m[6] * sR + m[7] * sG + m[8] * sB) >> QuantizationBits);
                if (!this.SkipDestinationNumericalTransfer)
                {
                    var transfer = this.destNumericalTransferFromLinear;
                    qR = transfer(qR);
                    qG = transfer(qG);
                    qB = transfer(qB);
                }
                return (DequantizeTo16Bit(qR), DequantizeTo16Bit(qG), DequantizeTo16Bit(qB));
            }
            
            /// <inheritdoc/>
            public override (double, double, double) Convert(double r, double g, double b)
            {
                var qR = Quantize(r);
                var qG = Quantize(g);
                var qB = Quantize(b);
                if (!this.SkipSourceNumericalTransfer)
                {
                    var transfer = this.srcNumericalTransferToLinear;
                    qR = transfer(qR);
                    qG = transfer(qG);
                    qB = transfer(qB);
                }
                var m = this.matrix;
                var sR = qR;
                var sG = qG;
                var sB = qB;
                qR = Clip((m[0] * sR + m[1] * sG + m[2] * sB) >> QuantizationBits);
                qG = Clip((m[3] * sR + m[4] * sG + m[5] * sB) >> QuantizationBits);
                qB = Clip((m[6] * sR + m[7] * sG + m[8] * sB) >> QuantizationBits);
                if (!this.SkipDestinationNumericalTransfer)
                {
                    var transfer = this.destNumericalTransferFromLinear;
                    qR = transfer(qR);
                    qG = transfer(qG);
                    qB = transfer(qB);
                }
                return ((double)qR / (QuantizationSteps - 1), (double)qG / (QuantizationSteps - 1), (double)qB / (QuantizationSteps - 1));
            }
        }
        
        
        // Implementation of Converter without conversion.
        class IdenticalConverter(ColorSpace srcColorSpace, bool skipSrcNumericalTransfer, ColorSpace destColorSpace, bool skipDestNumericalTransfer) : Converter(srcColorSpace, skipSrcNumericalTransfer, destColorSpace, skipDestNumericalTransfer)
        {
            /// <inheritdoc/>
            public override (byte, byte, byte) Convert(byte r, byte g, byte b) =>
                (r, g, b);
            
            /// <inheritdoc/>
            public override (ushort, ushort, ushort) Convert(ushort r, ushort g, ushort b) =>
                (r, g, b);
            
            /// <inheritdoc/>
            public override (double, double, double) Convert(double r, double g, double b) =>
                (r, g, b);

            /// <inheritdoc/>
            public override bool IsIdentical => true;
        }
        
        
        // Implementation of Converter with SIMD acceleration.
        class SimdConverter : Converter
        {
            // Fields.
            readonly Vector3 coeffB;
            readonly Vector3 coeffG;
            readonly Vector3 coeffR;
            readonly Func<long, long> destNumericalTransferFromLinear;
            readonly Func<long, long> srcNumericalTransferToLinear;
            
            // Constructor.
            public SimdConverter(ColorSpace srcColorSpace, bool skipSrcNumericalTransfer, ColorSpace destColorSpace, bool skipDestNumericalTransfer) : base(srcColorSpace, skipSrcNumericalTransfer, destColorSpace, skipDestNumericalTransfer)
            {
                var m1 = srcColorSpace.skiaColorSpaceXyz;
                var m2 = destColorSpace.skiaColorSpaceXyz.Invert();
                var m = SKColorSpaceXyz.Concat(m2, m1);
                this.coeffR = new(m[0, 0], m[1, 0], m[2, 0]);
                this.coeffG = new(m[0, 1], m[1, 1], m[2, 1]);
                this.coeffB = new(m[0, 2], m[1, 2], m[2, 2]);
                this.srcNumericalTransferToLinear = srcColorSpace.NumericalTransferToLinear;
                this.destNumericalTransferFromLinear = destColorSpace.NumericalTransferFromLinear;
            }
            
            /// <inheritdoc/>
            public override (byte, byte, byte) Convert(byte r, byte g, byte b)
            {
                var qR = (long)r << QuantizationBitsFrom8Bit;
                var qG = (long)g << QuantizationBitsFrom8Bit;
                var qB = (long)b << QuantizationBitsFrom8Bit;
                if (!this.SkipSourceNumericalTransfer)
                {
                    var transfer = this.srcNumericalTransferToLinear;
                    qR = transfer(qR);
                    qG = transfer(qG);
                    qB = transfer(qB);
                }
                var s = new Vector3(qR, qG, qB);
                qR = Clip((long)(Vector3.Dot(s, this.coeffR) + 0.5));
                qG = Clip((long)(Vector3.Dot(s, this.coeffG) + 0.5));
                qB = Clip((long)(Vector3.Dot(s, this.coeffB) + 0.5));
                if (!this.SkipDestinationNumericalTransfer)
                {
                    var transfer = this.destNumericalTransferFromLinear;
                    qR = transfer(qR);
                    qG = transfer(qG);
                    qB = transfer(qB);
                }
                return ((byte)(qR >> QuantizationBitsFrom8Bit), (byte)(qG >> QuantizationBitsFrom8Bit), (byte)(qB >> QuantizationBitsFrom8Bit));
            }
            
            /// <inheritdoc/>
            public override (ushort, ushort, ushort) Convert(ushort r, ushort g, ushort b)
            {
                var qR = (long)r << QuantizationBitsFrom16Bit;
                var qG = (long)g << QuantizationBitsFrom16Bit;
                var qB = (long)b << QuantizationBitsFrom16Bit;
                if (!this.SkipSourceNumericalTransfer)
                {
                    var transfer = this.srcNumericalTransferToLinear;
                    qR = transfer(qR);
                    qG = transfer(qG);
                    qB = transfer(qB);
                }
                var s = new Vector3(qR, qG, qB);
                qR = Clip((long)(Vector3.Dot(s, this.coeffR) + 0.5));
                qG = Clip((long)(Vector3.Dot(s, this.coeffG) + 0.5));
                qB = Clip((long)(Vector3.Dot(s, this.coeffB) + 0.5));
                if (!this.SkipDestinationNumericalTransfer)
                {
                    var transfer = this.destNumericalTransferFromLinear;
                    qR = transfer(qR);
                    qG = transfer(qG);
                    qB = transfer(qB);
                }
                return ((ushort)(qR >> QuantizationBitsFrom16Bit), (ushort)(qG >> QuantizationBitsFrom16Bit), (ushort)(qB >> QuantizationBitsFrom16Bit));
            }
            
            /// <inheritdoc/>
            public override (double, double, double) Convert(double r, double g, double b)
            {
                var qR = Quantize(r);
                var qG = Quantize(g);
                var qB = Quantize(b);
                if (!this.SkipSourceNumericalTransfer)
                {
                    var transfer = this.srcNumericalTransferToLinear;
                    qR = transfer(qR);
                    qG = transfer(qG);
                    qB = transfer(qB);
                }
                var s = new Vector3(qR, qG, qB);
                qR = Clip((long)(Vector3.Dot(s, this.coeffR) + 0.5));
                qG = Clip((long)(Vector3.Dot(s, this.coeffG) + 0.5));
                qB = Clip((long)(Vector3.Dot(s, this.coeffB) + 0.5));
                if (!this.SkipDestinationNumericalTransfer)
                {
                    var transfer = this.destNumericalTransferFromLinear;
                    qR = transfer(qR);
                    qG = transfer(qG);
                    qB = transfer(qB);
                }
                return ((double)qR / (QuantizationSteps - 1), (double)qG / (QuantizationSteps - 1), (double)qB / (QuantizationSteps - 1));
            }

            /// <inheritdoc/>
            public override bool IsSimdAccelerated => true;
        }


        /// <summary>
        /// CIE standard illuminant D50.
        /// </summary>
        public static (double, double, double) D50 = (0.9642, 1.0000, 0.8249);
        /// <summary>
        /// CIE standard illuminant D65.
        /// </summary>
        public static (double, double, double) D65 = (0.9504, 1.0000, 1.0889);


        /// <summary>
        /// Adobe RGB (1998).
        /// </summary>
        public static readonly ColorSpace AdobeRGB_1998 = new ColorSpace(
            ColorSpaceSource.BuiltIn,
            "Adobe-RGB-1998", 
            null, 
            SKColorSpaceTransferFn.TwoDotTwo,
            SKColorSpaceXyz.AdobeRgb,
            D65, 
            new Uri("https://en.wikipedia.org/wiki/Adobe_RGB_color_space"));

        /// <summary>
        /// ITU-R BT.2020.
        /// </summary>
        public static readonly ColorSpace BT_2020 = new ColorSpace(
            ColorSpaceSource.BuiltIn,
            "BT.2020", 
            null, 
            SKColorSpaceTransferFn.Rec2020,
            SKColorSpaceXyz.Rec2020,
            D65, 
            new Uri("https://en.wikipedia.org/wiki/Rec._2020"));

        /// <summary>
        /// ITU-R BT.2100 with HLG transfer.
        /// </summary>
        public static readonly ColorSpace BT_2100_HLG = new ColorSpace(
            ColorSpaceSource.BuiltIn,
            "BT.2100-HLG",
            null,
            SKColorSpaceTransferFn.Hlg,
            SKColorSpaceXyz.Rec2020,
            D65,
            new Uri("https://en.wikipedia.org/wiki/Rec._2100"));

        /// <summary>
        /// ITU-R BT.2100 with PQ transfer.
        /// </summary>
        public static readonly ColorSpace BT_2100_PQ = new ColorSpace(
            ColorSpaceSource.BuiltIn,
            "BT.2100-PQ",
            null,
            SKColorSpaceTransferFn.Pq,
            SKColorSpaceXyz.Rec2020,
            D65,
            new Uri("https://en.wikipedia.org/wiki/Rec._2100"));

        /// <summary>
        /// ITU-R BT.601 525-line.
        /// </summary>
        public static readonly ColorSpace BT_601_525Line = new ColorSpace(
            ColorSpaceSource.BuiltIn,
            "BT.601-525-line", 
            null, 
            new SKColorSpaceTransferFn()
            {
                G = 1 / 0.45f,
                A = 1 / 1.099f,
                B = 0.099f / 1.099f,
                C = 1 / 4.5f, 
                D = 0.081f, 
                E = 0.0f, 
                F = 0.0f
            },
            // primaries Bradford-adapted from the D65 white point to the D50 profile connection space
            new SKColorSpaceXyz(
                0.4162f, 0.3932f, 0.1548f,
                0.2217f, 0.7033f, 0.0751f,
                0.0136f, 0.0913f, 0.7204f
            ),
            D65,
            new Uri("https://en.wikipedia.org/wiki/Rec._601"));

        /// <summary>
        /// ITU-R BT.601 625-line.
        /// </summary>
        public static readonly ColorSpace BT_601_625Line = new ColorSpace(
            ColorSpaceSource.BuiltIn,
            "BT.601-625-line", 
            null, 
            new SKColorSpaceTransferFn()
            {
                G = 1 / 0.45f,
                A = 1 / 1.099f,
                B = 0.099f / 1.099f,
                C = 1 / 4.5f, 
                D = 0.081f, 
                E = 0.0f, 
                F = 0.0f
            },
            // primaries Bradford-adapted from the D65 white point to the D50 profile connection space
            new SKColorSpaceXyz(
                0.4553f, 0.3675f, 0.1415f,
                0.2323f, 0.7079f, 0.0599f,
                0.0146f, 0.1050f, 0.7059f
            ),
            D65,
            new Uri("https://en.wikipedia.org/wiki/Rec._601"));

        /// <summary>
        /// DCI-P3 (D63).
        /// </summary>
        public static readonly ColorSpace DCI_P3 = new ColorSpace(
            ColorSpaceSource.BuiltIn,
            "DCI-P3",
            null,
            new SKColorSpaceTransferFn()
            {
                G = 2.6f,
                A = 1f
            },
            SKColorSpaceXyz.DisplayP3,
            (0.894587, 1, 0.954416),
            new Uri("https://en.wikipedia.org/wiki/DCI-P3"));

        /// <summary>
        /// Default color space.
        /// </summary>
        public static readonly ColorSpace Default;

        /// <summary>
        /// Display-P3 (P3-D65).
        /// </summary>
        public static readonly ColorSpace Display_P3 = new ColorSpace(
            ColorSpaceSource.BuiltIn,
            "Display-P3", 
            null, 
            SKColorSpaceTransferFn.Srgb,
            SKColorSpaceXyz.DisplayP3,
            D65,
            new Uri("https://en.wikipedia.org/wiki/DCI-P3"));
        
        /// <summary>
        /// ProPhoto RGB (ROMM RGB).
        /// </summary>
        public static readonly ColorSpace ProPhoto_RGB = new ColorSpace(
            ColorSpaceSource.BuiltIn,
            "ProPhoto-RGB",
            null,
            new SKColorSpaceTransferFn()
            {
                G = 1.8f,
                A = 1f,
                C = 1f / 16f,
                D = 0.03125f
            },
            // primaries scaled to the D50 white point, which is already the D50 profile connection space
            new SKColorSpaceXyz(
                0.797672f, 0.135188f, 0.031340f,
                0.288041f, 0.711869f, 0.000090f,
                0.000000f, 0.000000f, 0.824900f
            ),
            D50,
            new Uri("https://en.wikipedia.org/wiki/ProPhoto_RGB_color_space"));

        /// <summary>
        /// sRGB.
        /// </summary>
        public static readonly ColorSpace Srgb = new ColorSpace(
            ColorSpaceSource.BuiltIn,
            "sRGB", 
            null, 
            SKColorSpaceTransferFn.Srgb,
            SKColorSpaceXyz.Srgb,
            D65, 
            new Uri("https://en.wikipedia.org/wiki/SRGB"));


        // Constants.
        const int QuantizationBits = 20;
        const int QuantizationBitsFrom16Bit = QuantizationBits - 16;
        const int QuantizationBitsFrom8Bit = QuantizationBits - 8;
        const int QuantizationSteps = 0x1 << QuantizationBits;
        const double QuantizationSteps2 = (double)QuantizationSteps * QuantizationSteps;


        // Static fields.
        static readonly SortedObservableList<ColorSpace> allColorSpaceList = new(Compare);
        static IAppSuiteApplication? app;
        static readonly Dictionary<string, ColorSpace> builtInColorSpaces = new()
        {
            { AdobeRGB_1998.Name, AdobeRGB_1998 },
            { BT_2020.Name, BT_2020 },
            { BT_2100_HLG.Name, BT_2100_HLG },
            { BT_2100_PQ.Name, BT_2100_PQ },
            { BT_601_525Line.Name, BT_601_525Line },
            { BT_601_625Line.Name, BT_601_625Line },
            { DCI_P3.Name, DCI_P3 },
            { Display_P3.Name, Display_P3 },
            { ProPhoto_RGB.Name, ProPhoto_RGB },
            { Srgb.Name, Srgb },
        };
        static volatile ILogger? logger;
        static readonly TaskFactory ioTaskFactory = new(new FixedThreadsTaskScheduler(1));
        static readonly Random random = new();
        static readonly SortedObservableList<ColorSpace> userDefinedColorSpaceList = new(Compare);
        static readonly Dictionary<string, ColorSpace> userDefinedColorSpaces = new();


        // Fields.
        string? customName;
        readonly bool hasTransferFunc;
        readonly long[] matrixFromXyz;
        readonly long[] matrixToXyz;
        readonly SKColorSpaceTransferFn numericalTransferFuncFromLinear;
        readonly SKColorSpaceTransferFn numericalTransferFuncToLinear;
        unsafe volatile long* numericalTransferTableFromLinear;
        unsafe volatile long* numericalTransferTableToLinear;
        readonly SKColorSpaceXyz skiaColorSpaceXyz;


        // Static initializer.
        static ColorSpace()
        {
            allColorSpaceList.AddAll(builtInColorSpaces.Values);
            AllColorSpaces = ListExtensions.AsReadOnly(allColorSpaceList);
            BuiltInColorSpaces = builtInColorSpaces.Values.ToList().Also(it =>
                it.Sort(Compare)).AsReadOnly();
            Default = Srgb;
            UserDefinedColorSpaces = ListExtensions.AsReadOnly(userDefinedColorSpaceList);
        }


        // Constructor.
        ColorSpace(ColorSpaceSource source, string name, string? customName, SKColorSpaceTransferFn transferFunc, SKColorSpaceXyz matrixToXyz, (double, double, double)? whitePoint, Uri? uri)
        {
            this.customName = customName;
            this.hasTransferFunc = !IsLinearTransferFunc(transferFunc);
            if (this.hasTransferFunc)
            {
                this.numericalTransferFuncToLinear = transferFunc;
                this.numericalTransferFuncFromLinear = transferFunc.Invert();
            }
            if (whitePoint.HasValue)
            {
                this.IsD65WhitePoint = AreEquivalentWhitePoints(whitePoint.Value, D65);
                this.IsD50WhitePoint = !this.IsD65WhitePoint && AreEquivalentWhitePoints(whitePoint.Value, D50);
            }
            this.IsLinear = !this.hasTransferFunc;
            this.skiaColorSpaceXyz = matrixToXyz;
            this.matrixToXyz = Quantize(this.skiaColorSpaceXyz);
            this.matrixFromXyz = Quantize(this.skiaColorSpaceXyz.Invert());
            this.Name = name;
            this.Source = source;
            this.Uri = uri;
            this.WhitePoint = whitePoint;
        }


        // Finalizer.
        unsafe ~ColorSpace()
        {
            if (this.numericalTransferTableFromLinear != null)
            {
                NativeMemory.Free(this.numericalTransferTableFromLinear);
                this.numericalTransferTableFromLinear = null;
            }
            if (this.numericalTransferTableToLinear != null)
            {
                NativeMemory.Free(this.numericalTransferTableToLinear);
                this.numericalTransferTableToLinear = null;
            }
        }


        /// <summary>
        /// Add user-defined color space.
        /// </summary>
        /// <param name="colorSpace">Color space to add.</param>
        /// <returns>True if color space has been added successfully.</returns>
        public static bool AddUserDefinedColorSpace(ColorSpace colorSpace)
        {
            if (!colorSpace.IsUserDefined)
                return false;
            var app = ColorSpace.app;
            if (app == null)
                return false;
            if (userDefinedColorSpaces.TryAdd(colorSpace.Name, colorSpace))
            {
                colorSpace.PropertyChanged += OnCustomColorSpacePropertyChanged;
                _ = colorSpace.SaveToFileAsync(Path.Combine(app.RootPrivateDirectoryPath, "ColorSpaces", $"{colorSpace.Name}.json"));
                allColorSpaceList.Add(colorSpace);
                userDefinedColorSpaceList.Add(colorSpace);
                return true;
            }
            return false;
        }


        // Check whether two color spaces are equivalent within the tolerance needed to absorb the fixed-point rounding of ICC profile encoding.
        static bool AreEquivalentColorSpaces(ColorSpace x, ColorSpace y)
        {
            // compare the RGB to XYZ matrices element by element
            const double matrixTolerance = 0.001;
            var matrixX = x.skiaColorSpaceXyz;
            var matrixY = y.skiaColorSpaceXyz;
            for (var i = 0; i < 3; ++i)
            {
                for (var j = 0; j < 3; ++j)
                {
                    if (Math.Abs(matrixX[i, j] - matrixY[i, j]) > matrixTolerance)
                        return false;
                }
            }

            // compare the transfer functions by sampling from non-linear to linear
            const double transferTolerance = 0.005;
            for (var i = 0; i <= 32; ++i)
            {
                var input = i / 32.0;
                if (Math.Abs(x.NumericalTransferToLinear(input) - y.NumericalTransferToLinear(input)) > transferTolerance)
                    return false;
            }
            return true;
        }


        // Check whether two white points are equivalent or not.
        static bool AreEquivalentWhitePoints((double, double, double) x, (double, double, double) y) =>
            Math.Abs(x.Item1 - y.Item1) <= 0.0001
            && Math.Abs(x.Item2 - y.Item2) <= 0.0001
            && Math.Abs(x.Item3 - y.Item3) <= 0.0001;


        /// <summary>
        /// Get all color spaces.
        /// </summary>
        /// <value></value>
        public static IList<ColorSpace> AllColorSpaces { get; }


        /// <summary>
        /// Get all built-in color spaces.
        /// </summary>
        public static IList<ColorSpace> BuiltInColorSpaces { get; }


        // Clip quantized color to valid range.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static long Clip(long color)
        {
            if (color < 0)
                return 0;
            if (color >= QuantizationSteps)
                return QuantizationSteps - 1;
            return color;
        }


        // Compare color spaces.
        static int Compare(ColorSpace? lhs, ColorSpace? rhs)
        {
            if (lhs == null)
                return rhs == null ? 0 : 1;
            if (rhs == null)
                return -1;
            if (lhs.IsBuiltIn)
                return rhs.IsBuiltIn ? string.CompareOrdinal(lhs.Name, rhs.Name) : -1;
            if (rhs.IsBuiltIn)
                return 1;
            if (lhs.IsSystemDefined)
                return rhs.IsSystemDefined ? string.CompareOrdinal(lhs.Name, rhs.Name) : -1;
            if (rhs.IsSystemDefined)
                return 1;
            return string.CompareOrdinal(lhs.Name, rhs.Name);
        }


        /// <summary>
        /// Create converter to convert between color spaces.
        /// </summary>
        /// <param name="dest">Destination color space.</param>
        /// <param name="skipSrcNumericalTransfer">Skip numerical transfer from source color space.</param>
        /// <param name="skipDestNumericalTransfer">Skip numerical transfer to target color space.</param>
        /// <returns>Converter.</returns>
        public Converter CreateConverter(ColorSpace dest, bool skipSrcNumericalTransfer, bool skipDestNumericalTransfer)
        {
            if (!this.IsConversionNeeded(dest, skipSrcNumericalTransfer, skipDestNumericalTransfer))
                return new IdenticalConverter(this, skipSrcNumericalTransfer, dest, skipDestNumericalTransfer);
            
            // Note: The performance of using SIMD it not better than default implementation on both x64 and arm64 (M1)
            //if (app?.Configuration.GetValueOrDefault(ConfigurationKeys.UseSimdAcceleration) == true && ImageProcessing.IsSimdSupported)
                //return new SimdConverter(this, skipSrcNumericalTransfer, dest, skipDestNumericalTransfer);
                
            return new DefaultConverter(this, skipSrcNumericalTransfer, dest, skipDestNumericalTransfer);
        }


        /// <summary>
        /// Get ot set custom name of color space.
        /// </summary>
        public string? CustomName 
        { 
            get => this.customName;
            set
            {
                if (this.IsBuiltIn)
                    throw new InvalidOperationException();
                if (this.customName == value)
                    return;
                this.customName = value;
                this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CustomName)));
                CustomNameChanged?.Invoke(null, new ColorSpaceEventArgs(this));
            }
        }


        /// <summary>
        /// Raise when custom name of one of custom color space has been changed.
        /// </summary>
        public static event EventHandler<ColorSpaceEventArgs>? CustomNameChanged;


        // Convert quantized color to the nearest 16-bit color.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ushort DequantizeTo16Bit(long color) =>
            (ushort)((color * ushort.MaxValue + (QuantizationSteps >> 1)) >> QuantizationBits);


        // Convert quantized color to the nearest 8-bit color.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static byte DequantizeTo8Bit(long color) =>
            (byte)((color * byte.MaxValue + (QuantizationSteps >> 1)) >> QuantizationBits);


        /// <inheritdoc/>
        public bool Equals(ColorSpace? colorSpace) =>
            colorSpace is not null 
            && this.Source == colorSpace.Source
            && (this.Source != ColorSpaceSource.SystemDefined || this.customName == colorSpace.customName)
            && this.numericalTransferFuncToLinear.Equals(colorSpace.numericalTransferFuncToLinear)
            && this.skiaColorSpaceXyz.Equals(colorSpace.skiaColorSpaceXyz);


        /// <inheritdoc/>
        public override bool Equals(object? obj)
        {
            if (obj is ColorSpace colorSpace)
                return this.Equals(colorSpace);
            return false;
        }


        /// <summary>
        /// Create <see cref="ColorSpace"/> instance from the matrix which converts RGB to CIE XYZ with D50 white point.
        /// </summary>
        /// <param name="source">Source of color space.</param>
        /// <param name="customName">Custom name.</param>
        /// <param name="matrixToXyz">Matrix which converts RGB to CIE XYZ with D50 white point.</param>
        /// <param name="transferFunc">Transfer function of the color space.</param>
        /// <param name="whitePoint">XYZ of white point.</param>
        /// <returns><see cref="ColorSpace"/>.</returns>
        public static ColorSpace FromMatrixToXyz(ColorSpaceSource source, string? customName, SKColorSpaceXyz matrixToXyz, SKColorSpaceTransferFn transferFunc, (double, double, double)? whitePoint)
        {
            if (source == ColorSpaceSource.BuiltIn)
                throw new ArgumentException();
            return new ColorSpace(source, GenerateRandomName(), customName, transferFunc, matrixToXyz, whitePoint, null);
        }


        /// <summary>
        /// Create <see cref="ColorSpace"/> instance from <see cref="SKColorSpace"/>.
        /// </summary>
        /// <param name="source">Source of color space.</param>
        /// <param name="customName">Custom name.</param>
        /// <param name="skColorSpace"><see cref="SKColorSpace"/>.</param>
        /// <param name="whitePoint">XYZ of white point.</param>
        /// <returns><see cref="ColorSpace"/>.</returns>
        public static ColorSpace FromSkiaColorSpace(ColorSpaceSource source, string? customName, SKColorSpace skColorSpace, (double, double, double)? whitePoint)
        {
            if (source == ColorSpaceSource.BuiltIn)
                throw new ArgumentException();
            var hasTransferFunc = skColorSpace.GetNumericalTransferFunction(out var transferFunc);
            if (!hasTransferFunc)
                transferFunc = SKColorSpaceTransferFn.Linear;
            return new ColorSpace(source, GenerateRandomName(), customName, transferFunc, skColorSpace.ToColorSpaceXyz(), whitePoint, null);
        }


        // Generate random name for color space.
        static string GenerateRandomName() => new char[8].Let(it =>
        {
            for (var i = it.Length - 1; i >= 0; --i)
            {
                var n = random.Next(36);
                if (n <= 9)
                    it[i] = (char)('0' + n);
                else
                    it[i] = (char)('a' + (n - 10));
            }
            return $"{new string(it)}-{(uint)DateTime.Now.ToBinary()}";
        });


        /// <inheritdoc/>
        public override int GetHashCode() => 
            (int)this.matrixToXyz[0];
        

        /// <summary>
        /// Get screen color space defined by system.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>Task of getting screen color space.</returns>
        public static Task<ColorSpace> GetSystemScreenColorSpaceAsync(CancellationToken cancellationToken = default) =>
            GetSystemScreenColorSpaceAsync(null, cancellationToken);


        /// <summary>
        /// Get screen color space defined by system.
        /// </summary>
        /// <param name="window">Window to get screen.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>Task of getting screen color space.</returns>
        public static async Task<ColorSpace> GetSystemScreenColorSpaceAsync(Avalonia.Controls.Window? window, CancellationToken cancellationToken = default)
        {
            // check state
            if (!IsSystemScreenColorSpaceSupported)
                throw new NotSupportedException();
            
            // get screen color space
            var systemColorSpace = await Task.Run(() =>
            {
                if (Platform.IsWindows)
                {
                    // use new API to get color profile
                    if (Platform.IsWindows10OrAbove)
                    {
                        try
                        {
                            // find monitor
                            var monitorInfo = new Win32.MONITORINFOEX() { cbSize = (uint)Marshal.SizeOf<Win32.MONITORINFOEX>() };
                            var windowBounds = (window?.Bounds).GetValueOrDefault();
                            var windowRect = new Win32.RECT()
                            {
                                left = (int)(windowBounds.Left + 0.5),
                                top = (int)(windowBounds.Top + 0.5),
                                right = (int)(windowBounds.Right + 0.5),
                                bottom = (int)(windowBounds.Bottom + 0.5),
                            };
                            var hMonitor = Win32.MonitorFromRect(ref windowRect, Win32.MONITOR.DEFAULTTONEAREST);
                            if (hMonitor == IntPtr.Zero)
                                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to get monitor which contains window.");
                            if (!Win32.GetMonitorInfo(hMonitor, ref monitorInfo))
                                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to get info of monitor which contains window.");

                            // get device info
                            var displayDevice = new Win32.DISPLAY_DEVICE() { cb = (uint)Marshal.SizeOf<Win32.DISPLAY_DEVICE>() };
                            if (!Win32.EnumDisplayDevices(monitorInfo.szDevice, 0, ref displayDevice, Win32.EDD.GET_DEVICE_INTERFACE_NAME))
                                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to get display device which contains window.");

                            // check color profile scope
                            var colorProfileScope = Win32.WCS_PROFILE_MANAGEMENT_SCOPE.SYSTEM_WIDE;
                            if (Win32.WcsGetUsePerUserProfiles(displayDevice.DeviceKey, Win32.CLASS.MONITOR, out var usePerUserProfiles) && usePerUserProfiles)
                                colorProfileScope = Win32.WCS_PROFILE_MANAGEMENT_SCOPE.CURRENT_USER;

                            // get color profile name (CPST_NONE gets the profile associated with the monitor; CPST_RGB_WORKING_SPACE would return the device-independent working space which is sRGB by default)
                            if (!Win32.WcsGetDefaultColorProfileSize(colorProfileScope, displayDevice.DeviceKey, Win32.COLORPROFILETYPE.ICC, Win32.COLORPROFILESUBTYPE.NONE, 0, out var colorProfileNameSize))
                                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to get size of name of color profile.");
                            var colorProfileName = new StringBuilder((int)colorProfileNameSize);
                            if (!Win32.WcsGetDefaultColorProfile(colorProfileScope, displayDevice.DeviceKey, Win32.COLORPROFILETYPE.ICC, Win32.COLORPROFILESUBTYPE.NONE, 0, colorProfileNameSize, colorProfileName))
                                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to get name of color profile.");

                            // get color directory
                            var colorDirPathSize = 512u << 1;
                            var colorDirPath = new StringBuilder((int)colorDirPathSize >> 1);
                            if (!Win32.GetColorDirectory(null, colorDirPath, ref colorDirPathSize))
                                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to get color directory.");

                            // load color profile
                            using var stream = new FileStream(Path.Combine(colorDirPath.ToString(), colorProfileName.ToString()), FileMode.Open, FileAccess.Read);
                            return LoadFromIccProfile(colorProfileName.ToString(), stream, ColorSpaceSource.SystemDefined);
                        }
                        catch (Exception ex)
                        {
                            logger?.LogError(ex, "Unable to get system color space on Windows 10+");
                        }
                    }

                    // get DC
                    var hWnd = (window?.TryGetPlatformHandle()?.Handle).GetValueOrDefault();
                    var hdc = Win32.GetWindowDC(hWnd);
                    if (hdc == IntPtr.Zero)
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to get DC of window or desktop.");

                    // load ICC profile
                    try
                    {
                        // get ICC profile name
                        var fileNameBufferSize = 512u;
                        var fileNameBuffer = new StringBuilder((int)fileNameBufferSize);
                        if (!Win32.GetICMProfile(hdc, ref fileNameBufferSize, fileNameBuffer))
                            throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to path of ICC profile of window or desktop.");

                        // load ICC profile
                        using var stream = new FileStream(fileNameBuffer.ToString(), FileMode.Open, FileAccess.Read);
                        return LoadFromIccProfile(fileNameBuffer.ToString(), stream, ColorSpaceSource.SystemDefined);
                    }
                    finally
                    {
                        Win32.ReleaseDC(hWnd, hdc);
                    }
                }
                if (Platform.IsMacOS)
                {
                    // get display ID
                    var windowBounds = (window?.Bounds).GetValueOrDefault();
                    var displayId = Display.GetDisplayFromRect(new()
                    {
                        Origin = { X = windowBounds.Left, Y = windowBounds.Top },
                        Size = { Width = windowBounds.Width, Height = windowBounds.Height },
                    });
                    if (displayId == Display.Invalid)
                        displayId = Display.GetMainDisplay();

                    // get color space
                    using var colorSpace = CGColorSpace.FromDisplay(displayId);
                    if (colorSpace.Model != CGColorSpaceModel.RGB)
                        throw new NotSupportedException($"Unsupported color model: {colorSpace.Model}.");
                    using var iccData = colorSpace.ToIccProfile();
                    if (iccData is null || iccData.Length == 0)
                        throw new Exception("Empty ICC profile from color space.");
                    return new MemoryStream().Use(it =>
                    {
                        it.Write(iccData.AsSpan());
                        it.Position = 0;
                        return LoadFromIccProfile(null, it, ColorSpaceSource.SystemDefined);
                    });
                }
                throw new NotSupportedException();
            }, cancellationToken);

            // use built-in color space instead
            foreach (var builtInColorSpace in builtInColorSpaces.Values)
            {
                if (builtInColorSpace.Equals(systemColorSpace))
                    return builtInColorSpace;
            }

            // complete
            return systemColorSpace;
        }


        // [Workaround] Apply inverse-HLG transfer.
        // Please refer to https://en.wikipedia.org/wiki/Hybrid_log%E2%80%93gamma
        static double HlgNumericalTransferFromLinear(double value)
        {
            if (value < 0)
                value = 0;
            else if (value > 1)
                value = 1;
            if (value <= 1.0 / 12)
                return Math.Sqrt(3 * value);
            return 0.17883277 * Math.Log(12 * value - 0.28466892) + 0.55991073;
        }


        // [Workaround] Apply HLG transfer.
        // Please refer to https://en.wikipedia.org/wiki/Hybrid_log%E2%80%93gamma
        static double HlgNumericalTransferToLinear(double value)
        {
            if (value < 0)
                value = 0;
            else if (value > 1)
                value = 1;
            if (value <= 0.5)
                return (value * value) / 3;
            return (Math.Pow(Math.E, (value - 0.55991073) / 0.17883277) + 0.28466892) / 12;
        }
        

        /// <summary>
        /// Initialize color space.
        /// </summary>
        /// <param name="app">Application.</param>
        /// <returns>Task of initialization.</returns>
        /// <remarks>Calling the method again by the same application is allowed and does nothing.</remarks>
        public static async Task InitializeAsync(IAppSuiteApplication app)
        {
            // check state
            if (ColorSpace.app is not null)
            {
                if (ColorSpace.app != app)
                    throw new InvalidOperationException("Color space has been initialized by another application.");
                return;
            }
            app.VerifyAccess();

            // attach to application
            ColorSpace.app = app;
            logger = app.LoggerFactory.CreateLogger(nameof(ColorSpace));

            logger.LogDebug("Initialize");

            // find color space files
            var directory = Path.Combine(app.RootPrivateDirectoryPath, "ColorSpaces");
            var fileNames = await ioTaskFactory.StartNew(() =>
            {
                try
                {
                    if (Directory.Exists(directory))
                        return Directory.GetFiles(directory, "*.json");
                    return Array.Empty<string>();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to get color space files in '{directory}'", directory);
                    return Array.Empty<string>();
                }
            });
            logger.LogDebug("Found {count} color space files", fileNames.Length);

            // load color space files
            foreach (var fileName in fileNames)
            {
                logger.LogTrace("Load color space file '{fileName}'", fileName);
                ColorSpace? colorSpace;
                try
                {
                    colorSpace = await LoadFromFileAsync(fileName);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to load color space file '{fileName}'", fileName);
                    continue;
                }
                if (userDefinedColorSpaces.TryAdd(colorSpace.Name, colorSpace))
                {
                    colorSpace.PropertyChanged += OnCustomColorSpacePropertyChanged;
                    allColorSpaceList.Add(colorSpace);
                    userDefinedColorSpaceList.Add(colorSpace);
                }
            }
            logger.LogDebug("{count} color space(s) loaded", userDefinedColorSpaces.Count);
        }
        

        /// <summary>
        /// Check whether the source of color space is <see cref="ColorSpaceSource.BuiltIn"/> or not.
        /// </summary>
        public bool IsBuiltIn => this.Source == ColorSpaceSource.BuiltIn;


        /// <summary>
        /// Check whether colors need to be converted to represent them in given color space or not.
        /// </summary>
        /// <param name="dest">Destination color space.</param>
        /// <param name="skipSrcNumericalTransfer">Skip numerical transfer from source color space.</param>
        /// <param name="skipDestNumericalTransfer">Skip numerical transfer to target color space.</param>
        /// <returns>True if conversion is needed.</returns>
        /// <remarks>Conversion between same color spaces is also needed if numerical transfer is skipped on one side only, unless the color space is linear.</remarks>
        public bool IsConversionNeeded(ColorSpace dest, bool skipSrcNumericalTransfer, bool skipDestNumericalTransfer) =>
            !this.Equals(dest) || (!this.IsLinear && skipSrcNumericalTransfer != skipDestNumericalTransfer);


        /// <summary>
        /// Check whether the white point is D50 or not.
        /// </summary>
        public bool IsD50WhitePoint { get; }


        /// <summary>
        /// Check whether the white point is D65 or not.
        /// </summary>
        public bool IsD65WhitePoint { get; }


        /// <summary>
        /// Check whether the source of color space is <see cref="ColorSpaceSource.Embedded"/> or not.
        /// </summary>
        public bool IsEmbedded => this.Source == ColorSpaceSource.Embedded;


        // [Workaround] Check whether given transfer function is HLG or not.
        // Please refer to third_party/skcms/skcms.cc in Skia source code.
        static bool IsHlgTransferFunc(SKColorSpaceTransferFn fn) =>
            fn.G < 0 && Math.Abs((int)fn.G - SKColorSpaceTransferFn.Hlg.G) <= 0.0000001;


        /// <summary>
        /// Check whether RGB in the color space is linear RGB or not.
        /// </summary>
        public bool IsLinear { get; }


        // Check whether given transfer function is linear or not.
        static bool IsLinearTransferFunc(SKColorSpaceTransferFn fn) =>
            Math.Abs(fn.G - 1) < 0.000001 && Math.Abs(fn.A - 1) < 0.000001 && fn.B == 0 && fn.C == 0 && fn.D == 0 && fn.E == 0 && fn.F == 0;


        /// <summary>
        /// Check whether the source of color space is <see cref="ColorSpaceSource.UserDefined"/> or not.
        /// </summary>
        public bool IsUserDefined => this.Source == ColorSpaceSource.UserDefined;


        /// <summary>
        /// Check whether system defined screen color space is supported or not. 
        /// </summary>
        public static bool IsSystemScreenColorSpaceSupported { get; } = Platform.IsWindows || Platform.IsMacOS;


        /// <summary>
        /// Check whether the source of color space is <see cref="ColorSpaceSource.SystemDefined"/> or not.
        /// </summary>
        public bool IsSystemDefined => this.Source == ColorSpaceSource.SystemDefined;


        /// <summary>
        /// Load color space from file.
        /// </summary>
        /// <param name="fileName">File name.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>Task of loading from file.</returns>
        public static Task<ColorSpace> LoadFromFileAsync(string fileName, CancellationToken cancellationToken = default) => ioTaskFactory.StartNew(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                throw new TaskCanceledException();
            if (!CarinaStudio.IO.File.TryOpenRead(fileName, 5000, out var stream) || stream == null)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new TaskCanceledException();
                throw new IOException($"Unable to open file '{fileName}' to load color space.");
            }
            return stream.Use(_ =>
            {
                // check root object
                using var jsonDocument = JsonDocument.Parse(stream);
                var rootObject = jsonDocument.RootElement;
                if (rootObject.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("Invalid color space file.");
                
                // get name and custom name
                var name = (string?)null;
                var customName = (string?)null;
                if (rootObject.TryGetProperty(nameof(Name), out var jsonProperty) && jsonProperty.ValueKind == JsonValueKind.String)
                    name = jsonProperty.GetString();
                if (rootObject.TryGetProperty(nameof(CustomName), out jsonProperty) && jsonProperty.ValueKind == JsonValueKind.String)
                    customName = jsonProperty.GetString();
                if (string.IsNullOrWhiteSpace(name))
                    throw new ArgumentException("No name of color space specified.");
                
                // get white point
                var whitePoint = ((double, double, double)?)null;
                if (rootObject.TryGetProperty(nameof(WhitePoint), out jsonProperty) 
                    && jsonProperty.ValueKind == JsonValueKind.Array
                    && jsonProperty.GetArrayLength() == 3)
                {
                    double[] values = new double[3];
                    var index = 0;
                    foreach (var jsonValue in jsonProperty.EnumerateArray())
                        values[index++] = jsonValue.GetDouble();
                    whitePoint = (values[0], values[1], values[2]);
                }
                
                // get transfer function
                var transferFunc = SKColorSpaceTransferFn.Empty;
                if (rootObject.TryGetProperty("NumericalTransferFunction", out jsonProperty) 
                    && jsonProperty.ValueKind == JsonValueKind.Array
                    && jsonProperty.GetArrayLength() == 7)
                {
                    float[] values = new float[7];
                    var index = 0;
                    foreach (var jsonValue in jsonProperty.EnumerateArray())
                        values[index++] = jsonValue.GetSingle();
                    transferFunc = new SKColorSpaceTransferFn(values);
                }

                // get matrix to XYZ D50
                SKColorSpaceXyz colorSpaceXyz;
                if (rootObject.TryGetProperty("MatrixToXyzD50", out jsonProperty) 
                    && jsonProperty.ValueKind == JsonValueKind.Array
                    && jsonProperty.GetArrayLength() == 9)
                {
                    float[] values = new float[9];
                    var index = 0;
                    foreach (var jsonValue in jsonProperty.EnumerateArray())
                        values[index++] = jsonValue.GetSingle();
                    colorSpaceXyz = new SKColorSpaceXyz(values);
                }
                else
                    throw new ArgumentException("No matrix to XYZ D50 of color space specified.");
                
                // create color space
                return new ColorSpace(ColorSpaceSource.UserDefined, name, customName, transferFunc, colorSpaceXyz, whitePoint, null);
            });
        }, cancellationToken);


        // Load color space from ICC profile.
        static ColorSpace LoadFromIccProfile(string? fileName, Stream stream, ColorSpaceSource source)
        {
            // check parameter
            if (source == ColorSpaceSource.BuiltIn)
                throw new ArgumentException();
            
            // read header
            var header = new byte[128];
            if (stream.Read(header, 0, 128) < 128)
                throw new ArgumentException("Invalid ICC profile header.");
            var profileSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan());
            if (profileSize >= 1L << 20)
                throw new ArgumentException($"Size of ICC profile is too large: {profileSize}.");
            
            // read profile to memory
            var profile = new byte[profileSize];
            Array.Copy(header, 0, profile, 0, 128);
            if (stream.Read(profile, 128, profile.Length - 128) < profile.Length - 128)
                throw new ArgumentException("Invalid ICC profile.");
            
            // parse profile (SKColorSpace.CreateIcc returns null for matrix profiles whose tone curves are tabulated and cannot be reduced to a parametric transfer function; such profiles are reconstructed manually below)
            var skiaColorSpace = SKColorSpace.CreateIcc(profile);
            
            // prepare data reading functions
            /*
            double ReadSFixed16Number(ReadOnlySpan<byte> buffer)
            {
                var value = BinaryPrimitives.ReadUInt32BigEndian(buffer);
                if (value == 0)
                    return 0;
                var integer = (short)(value >> 16);
                var fractional = (value & 0xffff) / 65536.0;
                return integer + fractional;
            }
            */
            
            // get white point, name, and (for the manual fall-back) RGB colorants and tone curve defined in profile
            var iccName = (string?)null;
            var whitePoint = ((double, double, double)?)null;
            var redColorant = ((double, double, double)?)null;
            var greenColorant = ((double, double, double)?)null;
            var blueColorant = ((double, double, double)?)null;
            var redTransferFunc = (SKColorSpaceTransferFn?)null;
            var offset = 132;
            for (var i = BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(128)); i > 0; --i, offset += 12)
            {
                var tag = BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(offset));
                switch (tag)
                {
                    case 0x64657363u: // 'desc' description
                        {
                            // skip reading name
                            if (iccName != null)
                                continue;
                            
                            // move to data block
                            var dataOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(offset + 4));
                            var dataSize = BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(offset + 8));
                            if (dataOffset < 0 || dataOffset + dataSize > profileSize)
                                continue;
                            
                            // read name
                            switch (BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(dataOffset)))
                            {
                                case 0x64657363u: // 'desc'
                                    {
                                        var strLength = (int)BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(dataOffset + 8));
                                        if (strLength > 1)
                                            iccName = Encoding.ASCII.GetString(profile, dataOffset + 12, strLength - 1);
                                    }
                                    break;
                                case 0x6d6c7563u: // 'mluc'
                                    {
                                        var langCount = BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(dataOffset + 8));
                                        var enUsName = (string?)null;
                                        var enName = (string?)null;
                                        dataOffset += 16;
                                        for (var langIndex = langCount; langIndex > 0; --langIndex)
                                        {
                                            var lang = Encoding.ASCII.GetString(profile, dataOffset, 4);
                                            var strLength = (int)BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(dataOffset + 4)) >> 1;
                                            if (strLength <= 0)
                                                break;
                                            if (BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(dataOffset + 8)) != 0x1cu)
                                                break;
                                            var str = new char[strLength].Let(it =>
                                            {
                                                var charDataOffset = dataOffset + 12;
                                                for (var cIndex = 0; cIndex < strLength; ++cIndex, charDataOffset += 2)
                                                    it[cIndex] = (char)BinaryPrimitives.ReadUInt16BigEndian(profile.AsSpan(charDataOffset));
                                                return new string(it);
                                            });
                                            if (lang == "enUS")
                                                enUsName = str;
                                            else if (lang.StartsWith("en"))
                                                enName = str;
                                            else if (iccName == null)
                                                iccName = str;
                                        }
                                        if (iccName == null)
                                        {
                                            if (enUsName != null)
                                                iccName = enUsName;
                                            else if (enName != null)
                                                iccName = enName;
                                        }
                                    }
                                    break;
                            }
                            if (iccName != null)
                                iccName = iccName.Trim();
                        }
                        break;
                    
                    case 0x77747074: // 'wtpt' white point
                        /*
                        {
                            // move to data block
                            var dataOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(offset + 4));
                            var dataSize = BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(offset + 8));
                            if (dataOffset < 0 || dataOffset + dataSize > profileSize)
                                continue;
                            
                            // read XYZ
                            if (BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(dataOffset)) == 0x58595a20) // 'XYZ '
                            {
                                var wpX = ReadSFixed16Number(profile.AsSpan(dataOffset + 8));
                                var wpY = ReadSFixed16Number(profile.AsSpan(dataOffset + 12));
                                var wpZ = ReadSFixed16Number(profile.AsSpan(dataOffset + 16));
                                whitePoint = (wpX, wpY, wpZ);
                            }
                        }
                        */
                        break;

                    case 0x7258595Au: // 'rXYZ' red colorant
                        if (skiaColorSpace is null)
                            redColorant = ReadXyzTag(profile, offset, profileSize);
                        break;

                    case 0x6758595Au: // 'gXYZ' green colorant
                        if (skiaColorSpace is null)
                            greenColorant = ReadXyzTag(profile, offset, profileSize);
                        break;

                    case 0x6258595Au: // 'bXYZ' blue colorant
                        if (skiaColorSpace is null)
                            blueColorant = ReadXyzTag(profile, offset, profileSize);
                        break;

                    case 0x72545243u: // 'rTRC' red tone reproduction curve
                        if (skiaColorSpace is null)
                            redTransferFunc = ReadTransferFuncTag(profile, offset, profileSize);
                        break;
                }
            }
            if (iccName == null && fileName != null)
                iccName = Path.GetFileNameWithoutExtension(fileName);
            
            // check whit point
            /*
            if (!whitePoint.HasValue)
            {
                logger?.LogWarning("No white point defined in ICC profile, use D65 as default");
                whitePoint = D65;
            }
            */

            // create color space from the Skia-parsed profile, or reconstruct it from the RGB colorants and tone curve when Skia cannot represent the profile
            SKColorSpaceXyz matrixToXyz;
            SKColorSpaceTransferFn transferFunc;
            if (skiaColorSpace is not null)
            {
                if (!skiaColorSpace.GetNumericalTransferFunction(out transferFunc))
                    transferFunc = SKColorSpaceTransferFn.Linear;
                matrixToXyz = skiaColorSpace.ToColorSpaceXyz();
            }
            else if (redColorant.HasValue && greenColorant.HasValue && blueColorant.HasValue)
            {
                var r = redColorant.Value;
                var g = greenColorant.Value;
                var b = blueColorant.Value;
                matrixToXyz = new SKColorSpaceXyz(
                [
                    (float)r.Item1, (float)g.Item1, (float)b.Item1,
                    (float)r.Item2, (float)g.Item2, (float)b.Item2,
                    (float)r.Item3, (float)g.Item3, (float)b.Item3,
                ]);
                transferFunc = redTransferFunc ?? SKColorSpaceTransferFn.TwoDotTwo;
            }
            else
                throw new ArgumentException("Unsupported ICC profile.");
            return new ColorSpace(source, GenerateRandomName(), iccName, transferFunc, matrixToXyz, whitePoint, null);

            // read an XYZ colorant tag as its (X, Y, Z) in the connection space.
            static (double, double, double)? ReadXyzTag(byte[] profile, int tagOffset, uint profileSize)
            {
                var dataOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(tagOffset + 4));
                var dataSize = BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(tagOffset + 8));
                if (dataOffset < 0 || dataOffset + dataSize > profileSize || dataSize < 20)
                    return null;
                if (BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(dataOffset)) != 0x58595A20u) // 'XYZ '
                    return null;
                return (
                    BinaryPrimitives.ReadInt32BigEndian(profile.AsSpan(dataOffset + 8)) / 65536.0,
                    BinaryPrimitives.ReadInt32BigEndian(profile.AsSpan(dataOffset + 12)) / 65536.0,
                    BinaryPrimitives.ReadInt32BigEndian(profile.AsSpan(dataOffset + 16)) / 65536.0);
            }

            // read a tone reproduction curve tag and approximate it as a parametric transfer function (device value to linear), or null when it cannot be parsed.
            static SKColorSpaceTransferFn? ReadTransferFuncTag(byte[] profile, int tagOffset, uint profileSize)
            {
                var dataOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(tagOffset + 4));
                var dataSize = BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(tagOffset + 8));
                if (dataOffset < 0 || dataOffset + dataSize > profileSize || dataSize < 12)
                    return null;
                switch (BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(dataOffset)))
                {
                    case 0x63757276u: // 'curv'
                        {
                            // a table maps device value (i / (count - 1)) to linear value; count 0 is linear and count 1 is a u8Fixed8 gamma
                            var count = BinaryPrimitives.ReadUInt32BigEndian(profile.AsSpan(dataOffset + 8));
                            if (count == 0)
                                return SKColorSpaceTransferFn.Linear;
                            if (count > (dataSize - 12) / 2)
                                return null;
                            if (count == 1)
                                return CreateGammaTransferFunc(BinaryPrimitives.ReadUInt16BigEndian(profile.AsSpan(dataOffset + 12)) / 256.0);

                            // recover the exact transfer function of a standard HDR curve that was sampled into a table, because HLG and PQ cannot be expressed as an ICC parametric curve
                            if (IsSampledTransferOf(profile, dataOffset, count, BT_2100_PQ))
                                return SKColorSpaceTransferFn.Pq;
                            if (IsSampledTransferOf(profile, dataOffset, count, BT_2100_HLG))
                                return SKColorSpaceTransferFn.Hlg;

                            // fit a single gamma to the table by least squares in log-log space
                            var sumXx = 0.0;
                            var sumXy = 0.0;
                            for (var i = 1u; i < count; ++i)
                            {
                                var x = Math.Log(i / (double)(count - 1));
                                var y = BinaryPrimitives.ReadUInt16BigEndian(profile.AsSpan((int)(dataOffset + 12 + i * 2))) / 65535.0;
                                if (y <= 0)
                                    continue;
                                sumXx += x * x;
                                sumXy += x * Math.Log(y);
                            }
                            return sumXx > 0 ? CreateGammaTransferFunc(sumXy / sumXx) : null;
                        }
                    case 0x70617261u: // 'para'
                        {
                            // parameters follow the ICC parametricCurveType definition, selected by the function type
                            var funcType = BinaryPrimitives.ReadUInt16BigEndian(profile.AsSpan(dataOffset + 8));
                            var paramCount = funcType switch { 0 => 1, 1 => 3, 2 => 4, 3 => 5, 4 => 7, _ => -1 };
                            if (paramCount < 0 || 12 + paramCount * 4 > dataSize)
                                return null;
                            double P(int index) => BinaryPrimitives.ReadInt32BigEndian(profile.AsSpan(dataOffset + 12 + index * 4)) / 65536.0;
                            return funcType switch
                            {
                                0 => CreateGammaTransferFunc(P(0)),
                                1 => P(1) != 0 ? new SKColorSpaceTransferFn { G = (float)P(0), A = (float)P(1), B = (float)P(2), C = 0f, D = (float)(-P(2) / P(1)), E = 0f, F = 0f } : null,
                                2 => P(1) != 0 ? new SKColorSpaceTransferFn { G = (float)P(0), A = (float)P(1), B = (float)P(2), C = 0f, D = (float)(-P(2) / P(1)), E = (float)P(3), F = (float)P(3) } : null,
                                3 => new SKColorSpaceTransferFn { G = (float)P(0), A = (float)P(1), B = (float)P(2), C = (float)P(3), D = (float)P(4), E = 0f, F = 0f },
                                _ => new SKColorSpaceTransferFn { G = (float)P(0), A = (float)P(1), B = (float)P(2), C = (float)P(3), D = (float)P(4), E = (float)P(5), F = (float)P(6) },
                            };
                        }
                    default:
                        return null;
                }
            }

            // create a pure-gamma parametric transfer function (device value to linear).
            static SKColorSpaceTransferFn CreateGammaTransferFunc(double gamma) =>
                new() { G = (float)gamma, A = 1f, B = 0f, C = 0f, D = 0f, E = 0f, F = 0f };

            // check whether a 'curv' look-up table (device value to linear) matches the transfer function of the given color space within tolerance.
            static bool IsSampledTransferOf(byte[] profile, int dataOffset, uint count, ColorSpace colorSpace)
            {
                for (var i = 0u; i < count; ++i)
                {
                    var sampled = BinaryPrimitives.ReadUInt16BigEndian(profile.AsSpan((int)(dataOffset + 12 + i * 2))) / 65535.0;
                    if (Math.Abs(sampled - colorSpace.NumericalTransferToLinear(i / (double)(count - 1))) > 0.01)
                        return false;
                }
                return true;
            }
        }


        /// <summary>
        /// Load ICC profile and create <see cref="ColorSpace"/>.
        /// </summary>
        /// <param name="stream">Stream to read ICC profile.</param>
        /// <param name="source">Source of color space.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>Task of loading ICC profile.</returns>
        public static Task<ColorSpace> LoadFromIccProfileAsync(Stream stream, ColorSpaceSource source, CancellationToken cancellationToken = default) => ioTaskFactory.StartNew(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                throw new TaskCanceledException();
            return LoadFromIccProfile((stream as FileStream)?.Name, stream, source);
        }, cancellationToken);


        /// <summary>
        /// Load ICC profile and create <see cref="ColorSpace"/>.
        /// </summary>
        /// <param name="fileName">File name of ICC profile.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>Task of loading ICC profile.</returns>
        public static Task<ColorSpace> LoadFromIccProfileAsync(string fileName, CancellationToken cancellationToken = default) => ioTaskFactory.StartNew(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                throw new TaskCanceledException();
            if (!CarinaStudio.IO.File.TryOpenRead(fileName, 5000, out var stream) || stream == null)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new TaskCanceledException();
                throw new IOException($"Unable to open file '{fileName}'.");
            }
            return stream.Use(it => LoadFromIccProfile(fileName, it, ColorSpaceSource.UserDefined));
        }, cancellationToken);
        

        /// <summary>
        /// Get name of color space.
        /// </summary>
        public string Name { get; }


        /// <summary>
        /// Transfer linear color to non-linear color.
        /// </summary>
        /// <param name="color">Normalized linear color.</param>
        /// <returns>Transferred color.</returns>
        public double NumericalTransferFromLinear(double color)
        {
            if (color < 0)
                color = 0;
            else if (color > 1)
                color = 1;
            if (this.IsLinear || !this.hasTransferFunc)
                return color;
            if (IsHlgTransferFunc(this.numericalTransferFuncToLinear))
                return HlgNumericalTransferFromLinear(color);
            return this.numericalTransferFuncFromLinear.Transform((float)color);
        }


        // Numerical transfer to non-linear color.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        unsafe long NumericalTransferFromLinear(long color)
        {
            if (this.IsLinear || !this.hasTransferFunc)
                return color;
            var table = this.numericalTransferTableFromLinear;
            if (table is not null)
                return table[color];
            lock (this)
            {
                table = this.numericalTransferTableFromLinear;
                if (table is null)
                {
                    table = (long*)NativeMemory.Alloc(sizeof(long) * QuantizationSteps);
                    var transferFunc = this.numericalTransferFuncFromLinear;
                    var maxQuantizedValue = (QuantizationSteps - 1);
                    if (IsHlgTransferFunc(transferFunc))
                    {
                        for (var i = maxQuantizedValue; i >= 0; --i)
                            table[i] = Clip((long)(HlgNumericalTransferFromLinear((double)i / maxQuantizedValue) * maxQuantizedValue + 0.5));
                    }
                    else
                    {
                        for (var i = maxQuantizedValue; i >= 0; --i)
                            table[i] = Clip((long)(transferFunc.Transform((float)i / maxQuantizedValue) * maxQuantizedValue + 0.5));
                    }
                    this.numericalTransferTableFromLinear = table;
                }
            }
            return table[color];
        }


        /// <summary>
        /// Transfer non-linear color to linear color.
        /// </summary>
        /// <param name="color">Normalized non-linear color.</param>
        /// <returns>Transferred color.</returns>
        public double NumericalTransferToLinear(double color)
        {
            if (color < 0)
                color = 0;
            else if (color > 1)
                color = 1;
            if (this.IsLinear || !this.hasTransferFunc)
                return color;
            if (IsHlgTransferFunc(this.numericalTransferFuncToLinear))
                return HlgNumericalTransferToLinear(color);
            return this.numericalTransferFuncToLinear.Transform((float)color);
        }


        // Numerical transfer to linear color. 
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        unsafe long NumericalTransferToLinear(long color)
        {
            if (this.IsLinear || !this.hasTransferFunc)
                return color;
            var table = this.numericalTransferTableToLinear;
            if (table is not null)
                return table[color];
            lock (this)
            {
                table = this.numericalTransferTableToLinear;
                if (table is null)
                {
                    table = (long*)NativeMemory.Alloc(sizeof(long) * QuantizationSteps);
                    var transferFunc = this.numericalTransferFuncToLinear;
                    var maxQuantizedValue = (QuantizationSteps - 1);
                    if (IsHlgTransferFunc(transferFunc))
                    {
                        for (var i = maxQuantizedValue; i >= 0; --i)
                            table[i] = Clip((long)(HlgNumericalTransferToLinear((double)i / maxQuantizedValue) * maxQuantizedValue + 0.5));
                    }
                    else
                    {
                        for (var i = maxQuantizedValue; i >= 0; --i)
                            table[i] = Clip((long)(transferFunc.Transform((float)i / maxQuantizedValue) * maxQuantizedValue + 0.5));
                    }
                    this.numericalTransferTableToLinear = table;
                }
            }
            return table[color];
        }


        // Called when property of custom color space changed.
        static void OnCustomColorSpacePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (sender is not ColorSpace colorSpace || !userDefinedColorSpaces.ContainsKey(colorSpace.Name))
                return;
            var app = ColorSpace.app;
            if (app == null)
                return;
            if (e.PropertyName == nameof(CustomName))
                _ = colorSpace.SaveToFileAsync(Path.Combine(app.RootPrivateDirectoryPath, "ColorSpaces", $"{colorSpace.Name}.json"));
        }


        /// <summary>
        /// Raised when property changed.
        /// </summary>
        public event PropertyChangedEventHandler? PropertyChanged;


        // Quantize 8-bit color, the bits are repeated to map the maximum color to the maximum quantized one.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static long Quantize(byte color) =>
            ((long)color << QuantizationBitsFrom8Bit) | ((long)color << (QuantizationBitsFrom8Bit - 8)) | ((long)color >> (16 - QuantizationBitsFrom8Bit));


        // Quantize 16-bit color, the bits are repeated to map the maximum color to the maximum quantized one.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static long Quantize(ushort color) =>
            ((long)color << QuantizationBitsFrom16Bit) | ((long)color >> (16 - QuantizationBitsFrom16Bit));


        // Quantize color.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static long Quantize(double color)
        {
            if (color < 0)
                return 0;
            if (color > 1)
                return QuantizationSteps - 1;
            return (long)(color * (QuantizationSteps - 1) + 0.5);
        }


        // Quantize matrix of XYZ color space.
        static long[] Quantize(SKColorSpaceXyz matrix) =>
        [
            (long)((double)matrix[0, 0] * QuantizationSteps + 0.5), (long)((double)matrix[1, 0] * QuantizationSteps + 0.5), (long)((double)matrix[2, 0] * QuantizationSteps + 0.5),
            (long)((double)matrix[0, 1] * QuantizationSteps + 0.5), (long)((double)matrix[1, 1] * QuantizationSteps + 0.5), (long)((double)matrix[2, 1] * QuantizationSteps + 0.5),
            (long)((double)matrix[0, 2] * QuantizationSteps + 0.5), (long)((double)matrix[1, 2] * QuantizationSteps + 0.5), (long)((double)matrix[2, 2] * QuantizationSteps + 0.5)
        ];


        /// <summary>
        /// Remove user-defined color space.
        /// </summary>
        /// <param name="colorSpace">Color space to remove.</param>
        /// <returns>True if color space has been removed successfully.</returns>
        public static bool RemoveUserDefinedColorSpace(ColorSpace colorSpace)
        {
            var app = ColorSpace.app;
            if (app == null)
                return false;
            if (userDefinedColorSpaces.Remove(colorSpace.Name))
            {
                // reset settings
                if (app.Settings.GetValueOrDefault(SettingKeys.DefaultColorSpaceName) == colorSpace.Name)
                    app.Settings.ResetValue(SettingKeys.DefaultColorSpaceName);
                if (app.Settings.GetValueOrDefault(SettingKeys.ScreenColorSpaceName) == colorSpace.Name)
                    app.Settings.ResetValue(SettingKeys.ScreenColorSpaceName);

                // detach from color space
                colorSpace.PropertyChanged -= OnCustomColorSpacePropertyChanged;

                // raise event
                RemovingUserDefinedColorSpace?.Invoke(null, new ColorSpaceEventArgs(colorSpace));

                // delete file
                var fileName = Path.Combine(app.RootPrivateDirectoryPath, "ColorSpaces", $"{colorSpace.Name}.json");
                _ = ioTaskFactory.StartNew(() =>
                    Global.RunWithoutError(() => File.Delete(fileName)));
                
                // remove from list
                userDefinedColorSpaceList.Remove(colorSpace);
                allColorSpaceList.Remove(colorSpace);
                return true;
            }
            return false;
        }


        /// <summary>
        /// Raise before removing user-defined color space.
        /// </summary>
        public static event EventHandler<ColorSpaceEventArgs>? RemovingUserDefinedColorSpace;


        /// <summary>
        /// Convert to L*a*b* D50 color space.
        /// </summary>
        /// <param name="r">R.</param>
        /// <param name="g">G.</param>
        /// <param name="b">B.</param>
        /// <returns>L*a*b* color.</returns>
        public (double, double, double) RgbToLab(byte r, byte g, byte b) =>
            XyzToLab(this.RgbToXyz(r, g, b));
        

        /// <summary>
        /// Convert to L*a*b* D50 color space.
        /// </summary>
        /// <param name="r">R.</param>
        /// <param name="g">G.</param>
        /// <param name="b">B.</param>
        /// <returns>L*a*b* color.</returns>
        public (double, double, double) RgbToLab(ushort r, ushort g, ushort b) =>
            XyzToLab(this.RgbToXyz(r, g, b));


        /// <summary>
        /// Convert to L*a*b* D50 color space.
        /// </summary>
        /// <param name="r">Normalized R.</param>
        /// <param name="g">Normalized G.</param>
        /// <param name="b">Normalized B.</param>
        /// <returns>L*a*b* color.</returns>
        public (double, double, double) RgbToLab(double r, double g, double b) =>
            XyzToLab(this.RgbToXyz(r, g, b));
        

        /// <summary>
        /// Convert to CIE xy chromaticity.
        /// </summary>
        /// <param name="r">R.</param>
        /// <param name="g">G.</param>
        /// <param name="b">B.</param>
        /// <returns>xy chromaticity.</returns>
        public (double, double) RgbToXyChromaticity(byte r, byte g, byte b) =>
            XyzToXyChromaticity(this.RgbToXyz(r, g, b));
        

        /// <summary>
        /// Convert to CIE xy chromaticity.
        /// </summary>
        /// <param name="r">R.</param>
        /// <param name="g">G.</param>
        /// <param name="b">B.</param>
        /// <returns>xy chromaticity.</returns>
        public (double, double) RgbToXyChromaticity(ushort r, ushort g, ushort b) =>
            XyzToXyChromaticity(this.RgbToXyz(r, g, b));


        /// <summary>
        /// Convert to CIE xy chromaticity.
        /// </summary>
        /// <param name="r">Normalized R.</param>
        /// <param name="g">Normalized G.</param>
        /// <param name="b">Normalized B.</param>
        /// <returns>xy chromaticity.</returns>
        public (double, double) RgbToXyChromaticity(double r, double g, double b) =>
            XyzToXyChromaticity(this.RgbToXyz(r, g, b));
        

        /// <summary>
        /// Convert from 8-bit RGB to XYZ D50 color space.
        /// </summary>
        /// <param name="r">R.</param>
        /// <param name="g">G.</param>
        /// <param name="b">B.</param>
        /// <returns>XYZ color.</returns>
        public (double, double, double) RgbToXyz(byte r, byte g, byte b)
        {
            var qR = (long)r << QuantizationBitsFrom8Bit;
            var qG = (long)g << QuantizationBitsFrom8Bit;
            var qB = (long)b << QuantizationBitsFrom8Bit;
            if (this.hasTransferFunc)
            {
                qR = this.NumericalTransferToLinear(qR);
                qG = this.NumericalTransferToLinear(qG);
                qB = this.NumericalTransferToLinear(qB);
            }
            var m = this.matrixToXyz;
            return (
                (m[0] * qR + m[1] * qG + m[2] * qB) / QuantizationSteps2,
                (m[3] * qR + m[4] * qG + m[5] * qB) / QuantizationSteps2,
                (m[6] * qR + m[7] * qG + m[8] * qB) / QuantizationSteps2
            );
        }


        /// <summary>
        /// Convert from 16-bit RGB to XYZ D50 color space.
        /// </summary>
        /// <param name="r">R.</param>
        /// <param name="g">G.</param>
        /// <param name="b">B.</param>
        /// <returns>XYZ color.</returns>
        public (double, double, double) RgbToXyz(ushort r, ushort g, ushort b)
        {
            var qR = (long)r << QuantizationBitsFrom16Bit;
            var qG = (long)g << QuantizationBitsFrom16Bit;
            var qB = (long)b << QuantizationBitsFrom16Bit;
            if (this.hasTransferFunc)
            {
                qR = this.NumericalTransferToLinear(qR);
                qG = this.NumericalTransferToLinear(qG);
                qB = this.NumericalTransferToLinear(qB);
            }
            var m = this.matrixToXyz;
            return (
                (m[0] * qR + m[1] * qG + m[2] * qB) / QuantizationSteps2,
                (m[3] * qR + m[4] * qG + m[5] * qB) / QuantizationSteps2,
                (m[6] * qR + m[7] * qG + m[8] * qB) / QuantizationSteps2
            );
        }


        /// <summary>
        /// Convert from RGB to XYZ D50 color space.
        /// </summary>
        /// <param name="r">Normalized R.</param>
        /// <param name="g">Normalized G.</param>
        /// <param name="b">Normalized B.</param>
        /// <returns>XYZ color.</returns>
        public (double, double, double) RgbToXyz(double r, double g, double b)
        {
            var qR = Quantize(r);
            var qG = Quantize(g);
            var qB = Quantize(b);
            if (this.hasTransferFunc)
            {
                qR = this.NumericalTransferToLinear(qR);
                qG = this.NumericalTransferToLinear(qG);
                qB = this.NumericalTransferToLinear(qB);
            }
            var m = this.matrixToXyz;
            return (
                (m[0] * qR + m[1] * qG + m[2] * qB) / QuantizationSteps2,
                (m[3] * qR + m[4] * qG + m[5] * qB) / QuantizationSteps2,
                (m[6] * qR + m[7] * qG + m[8] * qB) / QuantizationSteps2
            );
        }


        /// <summary>
        /// Generate the ICC profile which represents this color space.
        /// </summary>
        /// <returns>Byte array of the generated ICC profile.</returns>
        public byte[] SaveAsIccProfile()
        {
            using var stream = new MemoryStream();
            this.SaveAsIccProfile(stream);
            return stream.ToArray();
        }


        /// <summary>
        /// Save this color space as an ICC profile to the given stream.
        /// </summary>
        /// <param name="stream"><see cref="Stream"/> to write the ICC profile to.</param>
        /// <remarks>The profile is generated from the parameters of this color space as a standard ICC v2 RGB matrix/TRC display profile.</remarks>
        public void SaveAsIccProfile(Stream stream)
        {
            // build the data block of each tag (the three tone reproduction curves share a single block)
            var xyz = this.skiaColorSpaceXyz;
            var descData = CreateTextDescriptionData(this.CustomName ?? this.Name);
            var wtptData = CreateXyzTypeData(D50.Item1, D50.Item2, D50.Item3);
            var rXyzData = CreateXyzTypeData(xyz[0, 0], xyz[0, 1], xyz[0, 2]);
            var gXyzData = CreateXyzTypeData(xyz[1, 0], xyz[1, 1], xyz[1, 2]);
            var bXyzData = CreateXyzTypeData(xyz[2, 0], xyz[2, 1], xyz[2, 2]);
            var trcData = CreateTransferCurveData();
            var cprtData = CreateTextData("Generated by PixelViewer.");

            // lay out the data blocks after the header and tag table, aligning the start of each to a 4-byte boundary
            byte[][] dataBlocks = [ descData, wtptData, rXyzData, gXyzData, bXyzData, trcData, cprtData ];
            const int tagCount = 9;
            var offsets = new int[dataBlocks.Length];
            var offset = 128 + 4 + tagCount * 12;
            for (var i = 0; i < dataBlocks.Length; ++i)
            {
                offset = (offset + 3) & ~3;
                offsets[i] = offset;
                offset += dataBlocks[i].Length;
            }
            var profileSize = offset;

            // map each of the 9 tags to its data block (rTRC/gTRC/bTRC all reuse the shared curve block)
            (uint Signature, int Offset, int Size)[] tags =
            [
                (0x64657363u, offsets[0], descData.Length), // 'desc'
                (0x77747074u, offsets[1], wtptData.Length), // 'wtpt'
                (0x7258595Au, offsets[2], rXyzData.Length), // 'rXYZ'
                (0x6758595Au, offsets[3], gXyzData.Length), // 'gXYZ'
                (0x6258595Au, offsets[4], bXyzData.Length), // 'bXYZ'
                (0x72545243u, offsets[5], trcData.Length),  // 'rTRC'
                (0x67545243u, offsets[5], trcData.Length),  // 'gTRC'
                (0x62545243u, offsets[5], trcData.Length),  // 'bTRC'
                (0x63707274u, offsets[6], cprtData.Length), // 'cprt'
            ];

            // write the header
            var profile = new byte[profileSize];
            BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(0), (uint)profileSize);
            BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(8), 0x02400000u); // profile version 2.4
            BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(12), 0x6D6E7472u); // device class 'mntr'
            BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(16), 0x52474220u); // data color space 'RGB '
            BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(20), 0x58595A20u); // profile connection space 'XYZ '
            BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(36), 0x61637370u); // profile file signature 'acsp'
            BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(68), (int)Math.Round(D50.Item1 * 65536.0)); // PCS illuminant X (D50)
            BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(72), (int)Math.Round(D50.Item2 * 65536.0)); // PCS illuminant Y (D50)
            BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(76), (int)Math.Round(D50.Item3 * 65536.0)); // PCS illuminant Z (D50)

            // write the tag table
            BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(128), tagCount);
            var tagEntryOffset = 132;
            foreach (var (signature, tagOffset, tagSize) in tags)
            {
                BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(tagEntryOffset), signature);
                BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(tagEntryOffset + 4), (uint)tagOffset);
                BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(tagEntryOffset + 8), (uint)tagSize);
                tagEntryOffset += 12;
            }

            // write the data blocks
            for (var i = 0; i < dataBlocks.Length; ++i)
                dataBlocks[i].CopyTo(profile.AsSpan(offsets[i]));

            // write the profile to the stream
            stream.Write(profile, 0, profile.Length);

            // build the data of an 'XYZ ' type tag from an XYZ value.
            static byte[] CreateXyzTypeData(double x, double y, double z)
            {
                var data = new byte[20];
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0), 0x58595A20u); // 'XYZ '
                BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(8), (int)Math.Round(x * 65536.0));
                BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(12), (int)Math.Round(y * 65536.0));
                BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(16), (int)Math.Round(z * 65536.0));
                return data;
            }

            // build the data of a 'text' type tag from an ASCII string.
            static byte[] CreateTextData(string text)
            {
                var asciiBytes = Encoding.ASCII.GetBytes(text);
                var data = new byte[8 + asciiBytes.Length + 1];
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0), 0x74657874u); // 'text'
                asciiBytes.CopyTo(data.AsSpan(8));
                return data;
            }

            // build the data of a 'desc' (text description) type tag from a description string.
            static byte[] CreateTextDescriptionData(string text)
            {
                var asciiBytes = Encoding.ASCII.GetBytes(text);
                var asciiCount = asciiBytes.Length + 1;
                var data = new byte[12 + asciiCount + 78];
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0), 0x64657363u); // 'desc'
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), (uint)asciiCount);
                asciiBytes.CopyTo(data.AsSpan(12));
                return data;
            }

            // build the tone reproduction curve tag ('para' for a parametric transfer function, 'curv' for a linear or sampled one) of this color space.
            byte[] CreateTransferCurveData()
            {
                // use an identity 'curv' for a linear color space
                if (this.IsLinear || !this.hasTransferFunc)
                {
                    var data = new byte[12];
                    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0), 0x63757276u); // 'curv'
                    return data;
                }

                // sample HLG/PQ transfer functions into a 'curv' look-up table because they cannot be expressed as an ICC parametric curve
                var transferFunc = this.numericalTransferFuncToLinear;
                if (transferFunc.G < 0)
                {
                    const int lutSize = 1024;
                    var data = new byte[12 + lutSize * 2];
                    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0), 0x63757276u); // 'curv'
                    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), lutSize);
                    for (var i = 0; i < lutSize; ++i)
                    {
                        var linear = this.NumericalTransferToLinear((double)i / (lutSize - 1));
                        var quantized = (int)Math.Round(linear * 65535.0);
                        if (quantized < 0)
                            quantized = 0;
                        else if (quantized > 65535)
                            quantized = 65535;
                        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(12 + i * 2), (ushort)quantized);
                    }
                    return data;
                }

                // write a parametric 'para' curve (function type 4) directly from the transfer function
                var paraData = new byte[12 + 7 * 4];
                BinaryPrimitives.WriteUInt32BigEndian(paraData.AsSpan(0), 0x70617261u); // 'para'
                BinaryPrimitives.WriteUInt16BigEndian(paraData.AsSpan(8), 4); // function type 4
                float[] parameters = [ transferFunc.G, transferFunc.A, transferFunc.B, transferFunc.C, transferFunc.D, transferFunc.E, transferFunc.F ];
                for (var i = 0; i < parameters.Length; ++i)
                    BinaryPrimitives.WriteInt32BigEndian(paraData.AsSpan(12 + i * 4), (int)Math.Round(parameters[i] * 65536.0));
                return paraData;
            }
        }


        /// <summary>
        /// Save color space to file.
        /// </summary>
        /// <param name="fileName">File name.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>Task of saving to file.</returns>
        public Task SaveToFileAsync(string fileName, CancellationToken cancellationToken = default) => ioTaskFactory.StartNew(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                throw new TaskCanceledException();
            var directoryName = Path.GetDirectoryName(fileName);
            if (directoryName != null && !Directory.Exists(directoryName))
                Directory.CreateDirectory(directoryName);
            if (!CarinaStudio.IO.File.TryOpenWrite(fileName, 5000, out var stream) || stream == null)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new TaskCanceledException();
                throw new IOException($"Unable to open file '{fileName}' to save color space.");
            }
            logger?.LogTrace("Save color space '{name}' to '{fileName}'", this.Name, fileName);
            using (stream)
            {
                using var jsonWriter = new Utf8JsonWriter(stream, new JsonWriterOptions(){ Indented = true });
                jsonWriter.WriteStartObject();
                jsonWriter.WriteString(nameof(Name), this.Name);
                this.customName?.Let(it =>
                    jsonWriter.WriteString(nameof(CustomName), it));
                this.WhitePoint?.Let(wp =>
                {
                    jsonWriter.WritePropertyName(nameof(WhitePoint));
                    jsonWriter.WriteStartArray();
                    jsonWriter.WriteNumberValue(wp.Item1);
                    jsonWriter.WriteNumberValue(wp.Item2);
                    jsonWriter.WriteNumberValue(wp.Item3);
                    jsonWriter.WriteEndArray();
                });
                if (this.hasTransferFunc)
                {
                    var transferFunc = this.numericalTransferFuncToLinear;
                    jsonWriter.WritePropertyName("NumericalTransferFunction");
                    jsonWriter.WriteStartArray();
                    jsonWriter.WriteNumberValue(transferFunc.G);
                    jsonWriter.WriteNumberValue(transferFunc.A);
                    jsonWriter.WriteNumberValue(transferFunc.B);
                    jsonWriter.WriteNumberValue(transferFunc.C);
                    jsonWriter.WriteNumberValue(transferFunc.D);
                    jsonWriter.WriteNumberValue(transferFunc.E);
                    jsonWriter.WriteNumberValue(transferFunc.F);
                    jsonWriter.WriteEndArray();
                }
                this.skiaColorSpaceXyz.Let(it =>
                {
                    jsonWriter.WritePropertyName("MatrixToXyzD50");
                    jsonWriter.WriteStartArray();
                    foreach (var value in it.Values)
                        jsonWriter.WriteNumberValue(value);
                    jsonWriter.WriteEndArray();
                });
                jsonWriter.WriteEndObject();
            }
        }, cancellationToken);


        /// <summary>
        /// Select the default color space to save the image which is in this color space.
        /// </summary>
        /// <returns>This color space if it is almost same as one of built-in color spaces, or <see cref="Display_P3"/> otherwise.</returns>
        /// <remarks>Other color spaces, such as the ones of cameras, may be linear, which causes banding in 8-bit image, or have white point other than D50, which is handled differently between applications.</remarks>
        public ColorSpace SelectOutputColorSpace() =>
            TryGetBuiltInColorSpace(this, out _) ? this : Display_P3;


        /// <summary>
        /// Get source of color space.
        /// </summary>
        public ColorSpaceSource Source { get; }


        /// <summary>
        /// Get all user-defined color spaces.
        /// </summary>
        /// <value></value>
        public static IList<ColorSpace> UserDefinedColorSpaces { get; }


        /// <summary>
        /// Convert to <see cref="SKColorSpace"/>.
        /// </summary>
        /// <returns><see cref="SKColorSpace"/>.</returns>
        public SKColorSpace ToSkiaColorSpace() => 
            SKColorSpace.CreateRgb(this.numericalTransferFuncToLinear, this.skiaColorSpaceXyz);


        /// <inheritdoc/>
        public override string ToString() => this.CustomName ?? this.Name;


        /// <summary>
        /// Try get built-in color space which is almost same as given color space.
        /// </summary>
        /// <param name="reference">Given color space.</param>
        /// <param name="colorSpace">Found built-in color space, or <see cref="Default"/> if specific color space cannot be found.</param>
        /// <returns>True if specific color space can be found.</returns>
        public static bool TryGetBuiltInColorSpace(ColorSpace reference, out ColorSpace colorSpace)
        {
            if (reference.IsBuiltIn)
            {
                colorSpace = reference;
                return true;
            }
            foreach (var candidate in builtInColorSpaces.Values)
            {
                if (AreEquivalentColorSpaces(candidate, reference))
                {
                    colorSpace = candidate;
                    return true;
                }
            }
            colorSpace = Default;
            return false;
        }


        /// <summary>
        /// Try get color space by name.
        /// </summary>
        /// <param name="name">Name of color space.</param>
        /// <param name="colorSpace">Found color space, or <see cref="Default"/> if specific color space cannot be found.</param>
        /// <returns>True if specific color space can be found.</returns>
        public static bool TryGetColorSpace(string name, out ColorSpace colorSpace)
        {
            if (builtInColorSpaces.TryGetValue(name, out var value))
            {
                colorSpace = value;
                return true;
            }
            if (userDefinedColorSpaces.TryGetValue(name, out value))
            {
                colorSpace = value;
                return true;
            }
            colorSpace = Default;
            return false;
        }


        /// <summary>
        /// Try get color space which is almost same as given color space.
        /// </summary>
        /// <param name="reference">Given color space.</param>
        /// <param name="colorSpace">Found color space, or <see cref="Default"/> if specific color space cannot be found.</param>
        /// <returns>True if specific color space can be found.</returns>
        public static bool TryGetColorSpace(ColorSpace reference, out ColorSpace colorSpace)
        {
            if (TryGetBuiltInColorSpace(reference, out colorSpace))
                return true;
            foreach (var candidate in userDefinedColorSpaceList)
            {
                if (candidate.numericalTransferFuncToLinear.Equals(reference.numericalTransferFuncToLinear)
                    && candidate.skiaColorSpaceXyz.Equals(reference.skiaColorSpaceXyz))
                {
                    colorSpace = candidate;
                    return true;
                }
            }
            colorSpace = Default;
            return false;
        }


        /// <summary>
        /// Get URI to document of color space.
        /// </summary>
        public Uri? Uri { get; }


        /// <summary>
        /// Wait for IO tasks complete.
        /// </summary>
        /// <returns>Task of waiting.</returns>
        public static Task WaitForIOTasksAsync() => ioTaskFactory.StartNew(() => logger?.LogDebug("All I/O tasks completed"));


        /// <summary>
        /// Get XYZ of white point.
        /// </summary>
        public (double, double, double)? WhitePoint { get; }


        /// <summary>
        /// Convert from CIE xy chromaticity to Correlated Color Temperature.
        /// </summary>
        /// <param name="xy">xy chromaticity.</param>
        /// <returns>Correlated Color Temperature.</returns>
        public static double XyChromaticityToCct((double, double) xy) =>
            XyChromaticityToCct(xy.Item1, xy.Item2);


        /// <summary>
        /// Convert from CIE xy chromaticity to Correlated Color Temperature.
        /// </summary>
        /// <param name="x">x.</param>
        /// <param name="y">y.</param>
        /// <returns>Correlated Color Temperature.</returns>
        public static double XyChromaticityToCct(double x, double y)
        {
            var n = (x - 0.3320) / (y - 0.1858);
            var n2 = n * n;
            return Math.Floor(-449 * n2 * n + 3525 * n2 - 6823.3 * n + 5520.33);
        }


        /// <summary>
        /// Convert from XYZ D50 color space to L*a*b* D50 color space.
        /// </summary>
        /// <param name="xyz">XYZ color.</param>
        /// <returns>L*a*b* color.</returns>
        public static (double, double, double) XyzToLab((double, double, double) xyz) =>
            XyzToLab(xyz.Item1, xyz.Item2, xyz.Item3);


        /// <summary>
        /// Convert from XYZ D50 color space to L*a*b* D50 color space.
        /// </summary>
        /// <param name="x">X.</param>
        /// <param name="y">Y.</param>
        /// <param name="z">Z.</param>
        /// <returns>L*a*b* color.</returns>
        public static (double, double, double) XyzToLab(double x, double y, double z)
        {
            double Convert(double t) // https://en.wikipedia.org/wiki/CIELAB_color_space
            {
                if (t > 0.008856451679036)
                    return Math.Pow(t, 0.3333);
                return (t / 0.128418549346017) + 0.137931034482759;
            }
            var labL = 116 * Convert(y) - 16; // [0, 100]
            var labA = 500 * (Convert(x / 0.964212) - Convert(y)); // [-128, 128]
            var labB = 200 * (Convert(y) - Convert(z / 0.825188)); // [-128, 128]
            return (labL / 100, labA / 128, labB / 128);
        }


        /// <summary>
        /// Convert from XYZ D50 color space to RGB.
        /// </summary>
        /// <param name="x">X.</param>
        /// <param name="y">Y.</param>
        /// <param name="z">Z.</param>
        /// <returns>Normalized RGB color.</returns>
        public (double, double, double) XyzToRgb(double x, double y, double z)
        {
            var m = this.matrixFromXyz;
            var qX = (long)(x * QuantizationSteps + 0.5);
            var qY = (long)(y * QuantizationSteps + 0.5);
            var qZ = (long)(z * QuantizationSteps + 0.5);
            var qR = Clip((m[0] * qX + m[1] * qY + m[2] * qZ) >> QuantizationBits);
            var qG = Clip((m[3] * qX + m[4] * qY + m[5] * qZ) >> QuantizationBits);
            var qB = Clip((m[6] * qX + m[7] * qY + m[8] * qZ) >> QuantizationBits);
            if (this.hasTransferFunc)
            {
                qR = this.NumericalTransferFromLinear(qR);
                qG = this.NumericalTransferFromLinear(qG);
                qB = this.NumericalTransferFromLinear(qB);
            }
            return ((double)qR / QuantizationBits, (double)qG / QuantizationBits, (double)qB / QuantizationBits);
        }


        /// <summary>
        /// Convert from CIE XYZ to CIE xy chromaticity.
        /// </summary>
        /// <param name="xyz">XYZ color.</param>
        /// <returns>xy chromaticity.</returns>
        public static (double, double) XyzToXyChromaticity((double, double, double) xyz) =>
            XyzToXyChromaticity(xyz.Item1, xyz.Item2, xyz.Item3);


        /// <summary>
        /// Convert from CIE XYZ to CIE xy chromaticity.
        /// </summary>
        /// <param name="x">X.</param>
        /// <param name="y">Y.</param>
        /// <param name="z">Z.</param>
        /// <returns>xy chromaticity.</returns>
        public static (double, double) XyzToXyChromaticity(double x, double y, double z)
        {
            var xyz = (x + y + z);
            if (Math.Abs(xyz) >= 0.00000001)
                return (x / xyz, y / xyz);
            xyz = D50.Item1 + D50.Item2 + D50.Item3;
            return (D50.Item1 / xyz, D50.Item2 / xyz);
        }
    }


    /// <summary>
    /// Data for events relate to <see cref="ColorSpace"/>.
    /// </summary>
    class ColorSpaceEventArgs : EventArgs
    {
        /// <summary>
        /// Initialize new <see cref="ColorSpaceEventArgs"/> instance.
        /// </summary>
        /// <param name="colorSpace"><see cref="ColorSpace"/>.</param>
        public ColorSpaceEventArgs(ColorSpace colorSpace) =>
            this.ColorSpace = colorSpace;
        

        /// <summary>
        /// Get <see cref="ColorSpace"/>.
        /// </summary>
        public ColorSpace ColorSpace { get; }
    }


    /// <summary>
    /// Source of <see cref="ColorSpace"/>.
    /// </summary>
    enum ColorSpaceSource
    {
        /// <summary>
        /// Built-in.
        /// </summary>
        BuiltIn,
        /// <summary>
        /// System.
        /// </summary>
        SystemDefined,
        /// <summary>
        /// Embedded in file.
        /// </summary>
        Embedded,
        /// <summary>
        /// User defined.
        /// </summary>
        UserDefined,
    }
}