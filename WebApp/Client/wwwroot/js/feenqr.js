// FeenQR shared JavaScript helpers
window.feenqr = {
  // Track Chart.js instances to avoid duplicates
  _chartInstances: {},

  destroyChart: function (canvasId) {
    if (this._chartInstances[canvasId]) {
      this._chartInstances[canvasId].destroy();
      delete this._chartInstances[canvasId];
    }
  },

  renderTechCharts: function (dto) {
    try {
      // Destroy existing chart instances
      this.destroyChart("priceChart");
      this.destroyChart("rsiChart");

      // --- Price & Moving Averages Chart ---
      var priceCtx = document.getElementById("priceChart");
      if (!priceCtx) {
        console.warn("priceChart canvas not found");
        return;
      }

      var priceChart = new Chart(priceCtx, {
        type: "line",
        data: {
          labels: dto.dates,
          datasets: [
            {
              label: "Close",
              data: dto.close,
              borderColor: "#007bff",
              backgroundColor: "rgba(0, 123, 255, 0.1)",
              fill: false,
              borderWidth: 2,
              pointRadius: 1,
              pointHoverRadius: 4
            },
            {
              label: "SMA 20",
              data: dto.sma20,
              borderColor: "#6c757d",
              fill: false,
              borderWidth: 1.5,
              pointRadius: 0,
              borderDash: [4, 2]
            },
            {
              label: "SMA 50",
              data: dto.sma50,
              borderColor: "#28a745",
              fill: false,
              borderWidth: 1.5,
              pointRadius: 0,
              borderDash: [4, 2]
            },
            {
              label: "SMA 200",
              data: dto.sma200,
              borderColor: "#dc3545",
              fill: false,
              borderWidth: 1.5,
              pointRadius: 0,
              borderDash: [4, 2]
            }
          ]
        },
        options: {
          responsive: true,
          maintainAspectRatio: false,
          interaction: {
            intersect: false,
            mode: "index"
          },
          plugins: {
            legend: {
              position: "top",
              labels: { color: "#ccc", usePointStyle: true }
            }
          },
          scales: {
            x: {
              ticks: {
                color: "#999",
                maxTicksLimit: 10,
                maxRotation: 45
              },
              grid: { color: "rgba(255,255,255,0.05)" }
            },
            y: {
              ticks: { color: "#999" },
              grid: { color: "rgba(255,255,255,0.05)" }
            }
          }
        }
      });
      this._chartInstances["priceChart"] = priceChart;

      // --- RSI / MACD Combined Chart ---
      var rsiCtx = document.getElementById("rsiChart");
      if (!rsiCtx) {
        console.warn("rsiChart canvas not found");
        return;
      }

      var rsiChart = new Chart(rsiCtx, {
        type: "line",
        data: {
          labels: dto.dates,
          datasets: [
            {
              label: "RSI",
              data: dto.rsi,
              borderColor: "#ff9900",
              backgroundColor: "rgba(255, 153, 0, 0.1)",
              fill: false,
              borderWidth: 2,
              pointRadius: 1,
              pointHoverRadius: 4,
              yAxisID: "y-rsi"
            },
            {
              label: "MACD",
              data: dto.macd,
              borderColor: "#007bff",
              fill: false,
              borderWidth: 1.5,
              pointRadius: 0,
              yAxisID: "y-macd"
            },
            {
              label: "MACD Signal",
              data: dto.macdSignal,
              borderColor: "#dc3545",
              fill: false,
              borderWidth: 1.5,
              pointRadius: 0,
              borderDash: [4, 2],
              yAxisID: "y-macd"
            }
          ]
        },
        options: {
          responsive: true,
          maintainAspectRatio: false,
          interaction: {
            intersect: false,
            mode: "index"
          },
          plugins: {
            legend: {
              position: "top",
              labels: { color: "#ccc", usePointStyle: true }
            }
          },
          scales: {
            x: {
              ticks: {
                color: "#999",
                maxTicksLimit: 10,
                maxRotation: 45
              },
              grid: { color: "rgba(255,255,255,0.05)" }
            },
            "y-rsi": {
              type: "linear",
              display: true,
              position: "left",
              min: 0,
              max: 100,
              ticks: { color: "#ff9900" },
              grid: { color: "rgba(255,255,255,0.05)" },
              title: {
                display: true,
                text: "RSI",
                color: "#ff9900"
              }
            },
            "y-macd": {
              type: "linear",
              display: true,
              position: "right",
              ticks: { color: "#007bff" },
              grid: { drawOnChartArea: false },
              title: {
                display: true,
                text: "MACD",
                color: "#007bff"
              }
            }
          }
        }
      });
      this._chartInstances["rsiChart"] = rsiChart;

    } catch (error) {
      console.error("Error rendering tech charts:", error);
    }
  },

  exportPitchPdf: async function (containerId, fileName) {
    try {
      var element = document.getElementById(containerId);
      if (!element) {
        console.error("Container element not found:", containerId);
        return;
      }

      var canvas = await html2canvas(element, {
        scale: 2,
        useCORS: true,
        logging: false,
        backgroundColor: "#000000"
      });

      var imgData = canvas.toDataURL("image/png");
      var pdf = new window.jspdf.jsPDF("p", "pt", "a4");
      var imgWidth = 550;
      var pageHeight = 780;
      var imgHeight = (canvas.height * imgWidth) / canvas.width;
      var heightLeft = imgHeight;
      var position = 20;

      pdf.addImage(imgData, "PNG", 30, position, imgWidth, imgHeight);
      heightLeft -= pageHeight;

      while (heightLeft > 0) {
        position = heightLeft - imgHeight;
        pdf.addPage();
        pdf.addImage(imgData, "PNG", 30, position, imgWidth, imgHeight);
        heightLeft -= pageHeight;
      }

      pdf.save(fileName);
    } catch (error) {
      console.error("Error exporting PDF:", error);
    }
  },

  // Scroll a container's first child into view (used for active tab)
  scrollIntoView: function (elementId) {
    var el = document.getElementById(elementId);
    if (el) el.scrollIntoView({ behavior: "smooth", block: "start" });
  }
};

// ---- Safe named helpers (replace JS eval usage) ----
Object.assign(window.feenqr, {
  setTheme: function (theme) { window.currentTheme = theme === 'light' ? 'light' : 'dark'; },

  scrollToBottom: function (target) {
    var el = typeof target === 'string' ? (document.getElementById(target) || document.querySelector(target)) : target;
    if (el) el.scrollTop = el.scrollHeight;
  },

  focusElement: function (selector) {
    var el = document.querySelector(selector);
    if (el && el.focus) el.focus();
  },

  appendChatMessage: function (containerId, label, text) {
    var c = document.getElementById(containerId);
    if (!c) return;
    var d = document.createElement('div');
    d.className = 'chat-message';
    var s = document.createElement('strong');
    s.textContent = label + ':';
    d.appendChild(s);
    d.appendChild(document.createTextNode(' ' + (text == null ? '' : String(text))));
    c.appendChild(d);
    c.scrollTop = c.scrollHeight;
  },

  initHeatmap: function (type) {
    var name = 'create' + String(type).charAt(0).toUpperCase() + String(type).slice(1) + 'Heatmap';
    setTimeout(function () { if (typeof window[name] === 'function') window[name](); }, 200);
  },

  createStocksHeatmap: function (ds) { if (typeof window.createStocksHeatmap === 'function') window.createStocksHeatmap(ds); },
  createScreener: function (market, delay) {
    setTimeout(function () { if (typeof window.createScreenerWidget === 'function') window.createScreenerWidget(market); }, delay || 0);
  },
  createComparison: function (baseSymbol) {
    setTimeout(function () { if (typeof window.createComparisonChart === 'function') window.createComparisonChart(baseSymbol); }, 200);
  },
  initOwnershipWidgets: function () {
    setTimeout(function () {
      if (typeof window.createTopStoriesWidget === 'function') window.createTopStoriesWidget('topStoriesWidget');
      if (typeof window.createStockScreenerWidget === 'function') window.createStockScreenerWidget('stockScreenerWidget');
    }, 200);
  },
  initCalendarWidgets: function (tvSymbol) {
    setTimeout(function () {
      if (typeof window.createEconomicCalendarWidget === 'function') window.createEconomicCalendarWidget('economicCalendarWidget');
      if (typeof window.createTimelineWidget === 'function') window.createTimelineWidget('timelineWidget', tvSymbol);
    }, 200);
  },

  addComparisonSymbolFromInput: function (inputId) {
    var input = document.getElementById(inputId);
    if (input && input.value.trim() && typeof window.addComparisonSymbol === 'function') {
      window.addComparisonSymbol(input.value.trim().toUpperCase());
      input.value = '';
    }
  },

  updateFinancialsSymbol: function (symbol) {
    if (typeof window.createDashboardAdvancedChart === 'function') window.createDashboardAdvancedChart('financialsAdvancedChart', symbol);
    if (typeof window.refreshTradingViewWidget === 'function') {
      window.refreshTradingViewWidget('symbolProfileWidget', symbol);
      window.refreshTradingViewWidget('financialsOverviewWidget', symbol);
    }
  },

  setupSymbolSync: function () {
    window.currentSymbol = '';
    window.changeSymbol = function (symbol) {
      symbol = String(symbol == null ? '' : symbol);
      window.currentSymbol = symbol;
      ['companyProfileWidget', 'keyMetricsWidget', 'overviewPriceChart', 'businessDescWidget', 'performanceChart', 'marketDataChart', 'technicalChart']
        .forEach(function (id) {
          var c = document.getElementById(id);
          if (c && c.offsetParent !== null) {
            c.textContent = '';
            var w = document.createElement('div'); w.className = 'widget-loading';
            var s = document.createElement('div'); s.className = 'loading-spinner';
            w.appendChild(s); c.appendChild(w);
            setTimeout(function () { if (window.refreshTradingViewWidget) window.refreshTradingViewWidget(id, symbol); }, 50);
          }
        });
      var sym = symbol.split(':')[1] || symbol;
      document.querySelectorAll('.widget-symbol').forEach(function (el) { el.textContent = sym; });
      window.feenqr.appendChatMessage('chatMessages', 'System', 'Now viewing ' + sym);
    };
  },

  initGridStack: function () {
    if (typeof GridStack === 'undefined') return;
    var existing = document.querySelector('.grid-stack');
    if (existing && existing.gridstack) existing.gridstack.destroy(false);
    var grid = GridStack.init({
      column: 12, cellHeight: 80, margin: 12, float: true, animate: true,
      resizable: { handles: 'e, se, s, sw, w' },
      draggable: { handle: '.widget-header', scroll: true, appendTo: 'body' },
      minRow: 10, acceptWidgets: true, disableOneColumnMode: true
    });
    grid.on('resizestop', function (event, element) {
      var sym = window.currentSymbol || '';
      element.querySelectorAll('.tradingview-chart, .tradingview-widget').forEach(function (c) {
        if (c.id && window.refreshTradingViewWidget) setTimeout(function () { window.refreshTradingViewWidget(c.id, sym); }, 150);
      });
    });
  },

  initDashboardCharts: function (tvSymbol) {
    window.currentSymbol = tvSymbol;
    var tries = 0;
    function waitTV(cb) {
      if (typeof TradingView !== 'undefined') cb();
      else if (++tries < 100) setTimeout(function () { waitTV(cb); }, 100);
    }
    function showLoading(id) {
      var c = document.getElementById(id);
      if (!c) return;
      c.textContent = '';
      var w = document.createElement('div'); w.className = 'widget-loading';
      var s = document.createElement('div'); s.className = 'loading-spinner';
      w.appendChild(s); c.appendChild(w);
    }
    function init() {
      var ids = ['companyProfileWidget', 'keyMetricsWidget', 'businessDescWidget', 'performanceChart', 'marketDataChart',
        'financialsAdvancedChart', 'symbolProfileWidget', 'financialsOverviewWidget', 'technicalAdvancedChart'];
      if (document.getElementById('stocksHeatmapWidget') && typeof window.createStocksHeatmap === 'function') window.createStocksHeatmap('SPX500');
      if (document.getElementById('topStoriesWidget') && typeof window.createTopStoriesWidget === 'function') window.createTopStoriesWidget('topStoriesWidget');
      if (document.getElementById('stockScreenerWidget') && typeof window.createStockScreenerWidget === 'function') window.createStockScreenerWidget('stockScreenerWidget');
      if (document.getElementById('economicCalendarWidget') && typeof window.createEconomicCalendarWidget === 'function') window.createEconomicCalendarWidget('economicCalendarWidget');
      if (document.getElementById('timelineWidget') && typeof window.createTimelineWidget === 'function') window.createTimelineWidget('timelineWidget', tvSymbol);
      ids.forEach(function (id, i) {
        var c = document.getElementById(id);
        if (c && c.offsetParent !== null) {
          showLoading(id);
          setTimeout(function () { if (window.refreshTradingViewWidget) window.refreshTradingViewWidget(id, tvSymbol); }, 50 * i);
        }
      });
    }
    waitTV(function () { setTimeout(init, 200); });
  },

  renderTechnicalChartWidget: function (containerId, symbol) {
    var c = document.getElementById(containerId);
    if (!c) return;
    c.textContent = '';
    var s = document.createElement('script');
    s.type = 'text/javascript';
    s.src = 'https://s3.tradingview.com/external-embedding/embed-widget-advanced-chart.js';
    s.async = true;
    s.textContent = JSON.stringify({
      allow_symbol_change: true, calendar: false, details: true, hide_side_toolbar: false, hide_top_toolbar: false,
      hide_legend: false, hide_volume: false, hotlist: true, interval: 'D', locale: 'en', save_image: true, style: '1',
      symbol: String(symbol), theme: 'dark', timezone: 'Etc/UTC', backgroundColor: '#0F0F0F',
      gridColor: 'rgba(242, 242, 242, 0.06)', watchlist: [], withdateranges: true, compareSymbols: [], studies: [], autosize: true
    });
    c.appendChild(s);
  }
});
