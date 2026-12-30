const path = require('path');
const fs = require('fs');
const CopyWebpackPlugin = require('copy-webpack-plugin');

const template = path.resolve(__dirname, '../src/index.html');

// Writes index.html with a script tag for the bundle, whose name has a hash.
const indexHtml = {
  apply(compiler) {
    const { Compilation, sources } = compiler.webpack;
    compiler.hooks.thisCompilation.tap('IndexHtml', (compilation) => {
      compilation.fileDependencies.add(template);
      const stage = Compilation.PROCESS_ASSETS_STAGE_REPORT;
      compilation.hooks.processAssets.tap({ name: 'IndexHtml', stage }, () => {
        const scripts = compilation.entrypoints.get('main').getFiles()
          .filter((file) => file.endsWith('.js') && !compilation.getAsset(file).info.hotModuleReplacement)
          .map((file) => `  <script defer src="/${file}"></script>\n`);
        const html = fs.readFileSync(template, 'utf8').replace('</head>', () => scripts.join('') + '</head>');
        compilation.emitAsset('index.html', new sources.RawSource(html));
      });
    });
  }
};

module.exports = {
  mode: process.env.NODE_ENV === 'production' ? 'production' : 'development',
  entry: './frontend/src/index.tsx',
  output: {
    path: path.resolve(__dirname, '../../_output/UI'),
    filename: 'bundle.[contenthash:8].js',
    chunkFilename: 'chunks/[name].[contenthash:8].js',
    publicPath: '/',
    clean: true
  },
  resolve: {
    extensions: ['.ts', '.tsx', '.js', '.jsx']
  },
  module: {
    rules: [
      {
        test: /\.tsx?$/,
        use: {
          loader: 'ts-loader',
          options: {
            configFile: path.resolve(__dirname, 'tsconfig.json')
          }
        },
        exclude: /node_modules/
      },
      {
        test: /\.css$/,
        use: ['style-loader', 'css-loader']
      },
      {
        test: /\.(png|svg|jpg|jpeg|gif)$/i,
        type: 'asset/resource',
      }
    ]
  },
  plugins: [
    indexHtml,
    new CopyWebpackPlugin({
      patterns: [
        { from: './frontend/public/platforms', to: 'platforms' },
        { from: './frontend/src/assets/app_logo.png' }
      ]
    })
  ],
  devServer: {
    static: {
      directory: path.join(__dirname, '../../_output/UI')
    },
    historyApiFallback: true,
    // the proxy below reaches the API over loopback, which counts as a local request
    host: 'localhost',
    port: 7878,
    hot: true,
    proxy: [
      {
        context: ['/api'],
        target: 'http://127.0.0.1:5002',
        changeOrigin: true,
        secure: false
      }
    ]
  }
};
