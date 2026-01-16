using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
// OpenCV e Tesseract
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using OpenCvSharp.DnnSuperres;
using Tesseract;
using System.Text.RegularExpressions;
// Threading para o vídeo
using System.Windows.Threading;
// Aliases
using Window = System.Windows.Window;
using Point = System.Windows.Point;

namespace Identifica_Placa_BR
{
    public partial class MainWindow : Window
    {
        // --- VARIÁVEIS DE IMAGEM ---
        private Mat _matOriginal;    // Imagem carregada ou frame capturado
        private Mat _matGeometria;   // Imagem pós-correção de perspectiva (4 pontos)
        private Mat _matCachePesado; // Imagem pós-IA (para não recalcular sempre)

        // --- VARIÁVEIS DE PONTOS ---
        private List<Point> _pontosTela = new List<Point>();
        private List<Point2f> _pontosImagem = new List<Point2f>();

        // --- VARIÁVEIS DE VÍDEO ---
        private VideoCapture _videoCapture;
        private DispatcherTimer _timerVideo;
        private bool _isVideoPlaying = false;
        private int _totalFrames = 0;

        public MainWindow()
        {
            InitializeComponent();
        }

        // =========================================================
        // REGIÃO 1: CARREGAMENTO (IMAGEM E VÍDEO)
        // =========================================================

        // Carregar FOTO
        private void BtnLoad_Click(object sender, RoutedEventArgs e)
        {
            // Fecha vídeo se estiver aberto
            FecharVideoSeExistir();

            OpenFileDialog dlg = new OpenFileDialog();
            dlg.Filter = "Imagens|*.jpg;*.png;*.bmp;*.jpeg";
            if (dlg.ShowDialog() == true)
            {
                _matOriginal = Cv2.ImRead(dlg.FileName, ImreadModes.Color);
                ImgMain.Source = _matOriginal.ToBitmapSource();
                LimparTudo();
            }
        }

        // Carregar VÍDEO
        private void BtnLoadVideo_Click(object sender, RoutedEventArgs e)
        {
            FecharVideoSeExistir();

            OpenFileDialog dlg = new OpenFileDialog();
            dlg.Filter = "Vídeos|*.mp4;*.avi;*.mov;*.mkv";
            if (dlg.ShowDialog() == true)
            {
                _videoCapture = new VideoCapture(dlg.FileName);
                if (!_videoCapture.IsOpened())
                {
                    MessageBox.Show("Erro ao abrir vídeo. Formato não suportado.");
                    return;
                }

                // Configura Slider e Interface
                _totalFrames = (int)_videoCapture.Get(VideoCaptureProperties.FrameCount);
                SldVideo.Minimum = 0;
                SldVideo.Maximum = _totalFrames - 1;
                SldVideo.Value = 0;

                LblFrameVideo.Text = $"0 / {_totalFrames}";
                PanelVideo.Visibility = Visibility.Visible;
                LimparTudo();

                // Timer para Playback (aprox 30 FPS)
                _timerVideo = new DispatcherTimer();
                _timerVideo.Interval = TimeSpan.FromMilliseconds(33);
                _timerVideo.Tick += TimerVideo_Tick;

                // Mostra frame 0
                CarregarFrameDoVideo(0);
            }
        }

        private void FecharVideoSeExistir()
        {
            if (_timerVideo != null) _timerVideo.Stop();
            if (_videoCapture != null)
            {
                _videoCapture.Dispose();
                _videoCapture = null;
            }
            PanelVideo.Visibility = Visibility.Collapsed;
            _isVideoPlaying = false;
        }

        private void LimparTudo()
        {
            _matGeometria = null;
            _matCachePesado = null;
            ImgCrop.Source = null;
            TxtPlacaLida.Text = "";
            LblStatusPlaca.Text = "Aguardando ação...";
            _pontosTela.Clear();
            _pontosImagem.Clear();
            AtualizarVisualOverlay();
        }

        private void BtnResetPoints_Click(object sender, RoutedEventArgs e) => LimparTudo();


        // =========================================================
        // REGIÃO 2: CONTROLE DE VÍDEO
        // =========================================================

        private void TimerVideo_Tick(object? sender, EventArgs e)
        {
            if (SldVideo.Value < SldVideo.Maximum) SldVideo.Value++;
            else PararVideo();
        }

        private void SldVideo_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            // Quando o slider mexe (seja pelo timer ou pelo mouse), carregamos o frame
            CarregarFrameDoVideo((int)e.NewValue);
        }

        private void CarregarFrameDoVideo(int frameIndex)
        {
            if (_videoCapture == null || !_videoCapture.IsOpened()) return;

            _videoCapture.PosFrames = frameIndex;
            Mat frame = new Mat();
            _videoCapture.Read(frame);

            if (!frame.Empty())
            {
                // Atualiza visualização. Nota: _matOriginal muda a cada frame enquanto assiste.
                _matOriginal = frame;
                ImgMain.Source = _matOriginal.ToBitmapSource();
                LblFrameVideo.Text = $"{frameIndex} / {_totalFrames}";
            }
        }

        private void BtnPlay_Click(object sender, RoutedEventArgs e)
        {
            if (_isVideoPlaying) PararVideo(); else IniciarVideo();
        }
        private void IniciarVideo() { _isVideoPlaying = true; _timerVideo.Start(); }
        private void PararVideo() { _isVideoPlaying = false; _timerVideo.Stop(); }

        private void BtnNextFrame_Click(object sender, RoutedEventArgs e) { if (SldVideo.Value < SldVideo.Maximum) SldVideo.Value++; }
        private void BtnPrevFrame_Click(object sender, RoutedEventArgs e) { if (SldVideo.Value > 0) SldVideo.Value--; }

        // --- CAPTURAR FRAME ---
        private void BtnCapture_Click(object sender, RoutedEventArgs e)
        {
            PararVideo();

            // Fecha o vídeo, mas Mantém o _matOriginal (que é o último frame visto)
            if (_videoCapture != null)
            {
                _videoCapture.Dispose();
                _videoCapture = null;
            }
            PanelVideo.Visibility = Visibility.Collapsed;

            // Recarrega no componente de imagem para "fixar" o tamanho para os cálculos de ponto
            ImgMain.Source = _matOriginal.ToBitmapSource();

            MessageBox.Show("Frame Capturado!\nAgora marque os 4 cantos da placa.");
            LblStatusPlaca.Text = "Marque os 4 pontos...";
        }


        // =========================================================
        // REGIÃO 3: MOUSE E GEOMETRIA (4 PONTOS)
        // =========================================================

        private void GridContainer_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_matOriginal == null) return;
            if (_pontosTela.Count >= 4) return;

            Point pTela = e.GetPosition(GridContainer);
            Point2f? pReal = ConverterTelaParaImagem(pTela);

            if (pReal != null)
            {
                _pontosTela.Add(pTela);
                _pontosImagem.Add(pReal.Value);
                AtualizarVisualOverlay();

                if (_pontosTela.Count == 4)
                {
                    // Pontos completos: Inicia processamento
                    GerarBaseGeometrica();
                }
            }
        }

        private void AtualizarVisualOverlay()
        {
            LblPontosCount.Text = $"Pontos: {_pontosTela.Count}/4";
            P1.Visibility = Visibility.Collapsed; P2.Visibility = Visibility.Collapsed;
            P3.Visibility = Visibility.Collapsed; P4.Visibility = Visibility.Collapsed;
            PolySelection.Visibility = Visibility.Collapsed;

            var dots = new[] { P1, P2, P3, P4 };
            for (int i = 0; i < _pontosTela.Count; i++)
            {
                dots[i].Visibility = Visibility.Visible;
                Canvas.SetLeft(dots[i], _pontosTela[i].X - 5);
                Canvas.SetTop(dots[i], _pontosTela[i].Y - 5);
            }

            if (_pontosTela.Count > 1)
            {
                PolySelection.Visibility = Visibility.Visible;
                PolySelection.Points.Clear();
                foreach (var p in _pontosTela) PolySelection.Points.Add(p);
            }
        }

        private Point2f? ConverterTelaParaImagem(Point pTela)
        {
            double containerW = GridContainer.ActualWidth; double containerH = GridContainer.ActualHeight;
            var source = (BitmapSource)ImgMain.Source;
            double imgRealW = source.PixelWidth; double imgRealH = source.PixelHeight;

            double aspectC = containerW / containerH; double aspectI = imgRealW / imgRealH;
            double scale = 1, offsetX = 0, offsetY = 0;

            if (aspectI > aspectC)
            {
                scale = containerW / imgRealW; offsetY = (containerH - (imgRealH * scale)) / 2;
            }
            else
            {
                scale = containerH / imgRealH; offsetX = (containerW - (imgRealW * scale)) / 2;
            }

            double realX = (pTela.X - offsetX) / scale; double realY = (pTela.Y - offsetY) / scale;
            if (realX < 0 || realY < 0 || realX > imgRealW || realY > imgRealH) return null;
            return new Point2f((float)realX, (float)realY);
        }


        // =========================================================
        // REGIÃO 4: PIPELINE DE PROCESSAMENTO (IA + FILTROS)
        // =========================================================

        // Passo A: Perspectiva (Roda 1 vez ao marcar pontos)
        private void GerarBaseGeometrica()
        {
            float w = 400; float h = 130;
            Point2f[] src = _pontosImagem.ToArray();
            Point2f[] dst = { new Point2f(0, 0), new Point2f(w, 0), new Point2f(w, h), new Point2f(0, h) };

            Mat m = Cv2.GetPerspectiveTransform(src, dst);
            _matGeometria = new Mat();
            Cv2.WarpPerspective(_matOriginal, _matGeometria, m, new OpenCvSharp.Size(w, h));

            AtualizarCachePesado();
        }

        // Passo B: IA (Roda quando marca pontos ou clica no Checkbox)
        private void AtualizarCachePesado()
        {
            if (_matGeometria == null) return;

            if (ChkSuperRes.IsChecked == true)
            {
                try
                {
                    Mouse.OverrideCursor = Cursors.Wait;
                    string path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models", "EDSR_x4.pb");

                    if (System.IO.File.Exists(path))
                    {
                        using (var dnn = new DnnSuperResImpl("edsr", 4))
                        {
                            dnn.ReadModel(path);
                            _matCachePesado = new Mat();
                            dnn.Upsample(_matGeometria, _matCachePesado);
                        }
                    }
                    else
                    {
                        _matCachePesado = _matGeometria.Clone();
                    }
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); _matCachePesado = _matGeometria.Clone(); }
                finally { Mouse.OverrideCursor = null; }
            }
            else
            {
                _matCachePesado = _matGeometria.Clone();
            }

            AplicarFiltrosLeves();
        }

        // Passo C: Filtros Visuais (Instantâneo)
        private Mat AplicarFiltrosLeves()
        {
            if (_matCachePesado == null) return null;
            Mat m = _matCachePesado.Clone();

            // Cinza
            if (m.Channels() > 1) Cv2.CvtColor(m, m, ColorConversionCodes.BGR2GRAY);

            // Sharpen
            if (SldSharpen.Value > 0)
            {
                float strength = (float)SldSharpen.Value;
                float[] data = { 0, -1, 0, -1, 5 + strength, -1, 0, -1, 0 };
                Mat kernel = new Mat(3, 3, MatType.CV_32F);
                System.Runtime.InteropServices.Marshal.Copy(data, 0, kernel.Data, data.Length);
                kernel = kernel / (1 + strength);
                Cv2.Filter2D(m, m, -1, kernel);
            }

            // Morfologia
            if (RbDilate.IsChecked == true)
            {
                var k = Cv2.GetStructuringElement(MorphShapes.Rect, new OpenCvSharp.Size(2, 2));
                Cv2.Erode(m, m, k);
            }
            else if (RbErode.IsChecked == true)
            {
                var k = Cv2.GetStructuringElement(MorphShapes.Rect, new OpenCvSharp.Size(2, 2));
                Cv2.Dilate(m, m, k);
            }

            // Threshold
            Cv2.Threshold(m, m, SldThreshold.Value, 255, ThresholdTypes.Binary);

            // Invert
            if (ChkInverter.IsChecked == true) Cv2.BitwiseNot(m, m);

            ImgCrop.Source = m.ToBitmapSource();
            return m;
        }

        // Eventos de UI
        private void ChkSuperRes_Changed(object sender, RoutedEventArgs e) => AtualizarCachePesado();
        private void ParametrosChanged(object sender, RoutedEventArgs e) => AplicarFiltrosLeves();


        // =========================================================
        // REGIÃO 5: OCR
        // =========================================================

        private void BtnOCR_Click(object sender, RoutedEventArgs e)
        {
            Mat final = AplicarFiltrosLeves();
            if (final == null) return;

            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                string path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tessdata");

                using (var engine = new TesseractEngine(path, "eng", EngineMode.Default))
                {
                    engine.SetVariable("tessedit_char_whitelist", "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-");
                    using (var img = Pix.LoadFromMemory(final.ToBytes(".bmp")))
                    {
                        using (var page = engine.Process(img, PageSegMode.SingleBlock))
                        {
                            string t = page.GetText().Trim().Replace(" ", "").ToUpper();
                            ValidarPlaca(t);
                        }
                    }
                }
            }
            catch (Exception ex) { MessageBox.Show("Erro OCR: " + ex.Message); }
            finally { Mouse.OverrideCursor = null; }
        }

        private void ValidarPlaca(string texto)
        {
            string limpo = Regex.Replace(texto, "[^A-Z0-9]", "");
            var regexMercosul = new Regex(@"[A-Z]{3}[0-9][A-Z][0-9]{2}");
            var regexCinza = new Regex(@"[A-Z]{3}[0-9]{4}");

            if (regexMercosul.IsMatch(limpo))
            {
                TxtPlacaLida.Text = regexMercosul.Match(limpo).Value;
                LblStatusPlaca.Text = "MERCOSUL DETECTADA";
                LblStatusPlaca.Foreground = System.Windows.Media.Brushes.Green;
            }
            else if (regexCinza.IsMatch(limpo))
            {
                string p = regexCinza.Match(limpo).Value;
                TxtPlacaLida.Text = p.Insert(3, "-");
                LblStatusPlaca.Text = "PADRÃO ANTIGO DETECTADO";
                LblStatusPlaca.Foreground = System.Windows.Media.Brushes.Green;
            }
            else
            {
                TxtPlacaLida.Text = limpo;
                LblStatusPlaca.Text = "Leitura Inconclusiva";
                LblStatusPlaca.Foreground = System.Windows.Media.Brushes.Orange;
            }
        }
    }
}