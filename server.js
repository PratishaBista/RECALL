// following are the module imports to create HTTPS server, file system access, path handling and parse request URLs
const https = require("https");
const fs = require("fs");
const path = require("path");
const url = require("url");

// reading the self-signed certificate and private key files synchronously from cert directory
const options = {
  key: fs.readFileSync(path.join(__dirname, "cert", "key.pem")), //_dirname gives the current directory of this server.js file
  cert: fs.readFileSync(path.join(__dirname, "cert", "cert.pem")), //fs.readFileSync reads the file synchronously and returns the content
};

// creating HTTPS server with the options containing key and certificate
/*
https.createServer(options, requestListener) creates the server with SSL
requestListener is a callback function which will be called on every request to the server
The requestListener function takes two arguments: req (incoming request) and res (server response)
url.parse(req.url) is used to parse the request URL, it figures out which file is being requested by the client 
map sets correct MIME(Multipurpose Internet Mail Extensions) type for different file extensions like .html, .js, .css
fs.readFile(pathname, callback) reads the requested file from the disk asynchronously
If file is found, it sets the correct Content-Type header and sends the file data as response
If file is not found, it sends a 404 error response
res.end() ends the response process and sends the data to the client
*/
const server = https.createServer(options, (req, res) => {
  const parsedUrl = url.parse(req.url);
  let pathname = `.${parsedUrl.pathname}`;

  if (pathname === "./") {
    pathname = "./index.html";
  }

  const ext = path.parse(pathname).ext;
  const map = {
    ".html": "text/html",
    ".js": "text/javascript",
    ".css": "text/css",
  };

  fs.readFile(pathname, (error, data) => {
    if (error) {
      res.statusCode = 404;
      res.end(`File not found: ${pathname}`);
      return;
    }

    res.setHeader("Content-Type", map[ext] || "text/plain");
    res.end(data);
  });
});

const PORT = 8443;
server.listen(PORT, () => {
  console.log(
    `check https://localhost:${PORT} in your browser for HTTPS server`
  );
});
