# BCN Wallet 1.3.0

## Updated walletd and bytecoind

- The wallet now ships the community build **3.5.1-p5** of `walletd` and `bytecoind` instead of the official bcndev 3.5.1. It is the bcndev 3.5.1 code plus the community patches. The consensus rules are the same.
- **Better stability in full-node mode.** Updating is recommended to everybody who runs the wallet with the blockchain.
- Wallet files, settings and the downloaded blockchain stay as they are. Nothing has to be synchronised again.
- The build is reproducible: source, patches and instructions are on the [release page](https://github.com/bytecoinBCN-community/bytecoin/releases/tag/v3.5.1-p5).

## Smaller changes

- If the wallet downloads the programs itself, it now checks the SHA-256 of `walletd.exe` and `bytecoind.exe` too, not only of the archive, and replaces the old files only after both checks pass.
- The installer shows the right version number (1.2.0 still showed 1.0.0).
- The links under the start screen now include the web wallet (web.bytecoin.community) and BCN P2P (latest release on GitHub).
- An update now goes into the folder where the wallet is already installed, also if that folder was changed at the first install. Before, the installer always offered the default folder, which could leave a second copy.