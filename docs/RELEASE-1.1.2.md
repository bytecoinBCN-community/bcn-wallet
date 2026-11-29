# BCN Wallet 1.1.2

## New: P2P exchange

- **P2P exchange** in the menu: what BCN P2P (the community's peer-to-peer exchange, a separate program) is, the five steps of a deal (offer, BCN deposit that opens with two of three keys, payment in the other coin, release, dispute), and the warnings to read before trading: trial limits and no independent audit yet, what the access switch allows, payment order, irreversible payments, crypto only, scams, never sharing the 24 words, the small BCN market, few arbitrators during the trial.
- **Allow BCN P2P** (on the new page and in Settings, one setting): off by default, turning it on asks for the wallet password. While it is on and a wallet is open, BCN P2P can use this wallet's walletd through `%LOCALAPPDATA%\BCN Wallet\p2p-link.json`, readable by the current Windows user only. The file is removed when the wallet closes or access is turned off.
- **Start BCN P2P**: finds BCNP2P.exe next to the wallet, in a neighbouring BCNP2P folder or in `%LOCALAPPDATA%\Programs\BCN P2P`.
