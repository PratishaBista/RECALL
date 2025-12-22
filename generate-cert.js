const fs = require("fs"); // thi is a file system module which allows us to read/write files, fs will be used to write the key and certificate to the disk
const { generateKeyPairSync } = require("crypto"); // this generates public/private key pairs

// generating key pair in RSA algorithm in 2048 bits length (in memory)
const { privateKey, publicKey } = generateKeyPairSync("rsa", {
  modulusLength: 2048, // encryption strength is 2048 bits, more bits means more security but slower performance
});

// writing private and public key to cert.pem file in PEM format

fs.writeFileSync(
  "./cert/key.pem",
  // converting the key to PEM format
  privateKey.export({
    type: "pkcs1", // "pkcs1" is a standard for RSA keys/ private key
    format: "pem", // "pem" is a base64 encoded format with header and footer
  })
);

fs.writeFileSync(
  "./cert/cert.pem",
  publicKey.export({
    type: "spki", // "spki" is a standard for public keys / certificate
    format: "pem",
  })
);

console.log("Check ./cert/ for generated self-signed certificate");
