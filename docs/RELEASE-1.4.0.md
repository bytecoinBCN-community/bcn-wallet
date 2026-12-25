# BCN Wallet 1.4.0

## New: encrypted messages

- **Messages** in the menu: received and sent messages, a counter of unread ones, reply with one click. Only the recipient can read a message, and you the ones you sent.
- **Send** has a message field: up to 4096 bytes, with or without an amount. A message costs at least 100 BCN, paid to the miner; the exact fee is shown before you confirm. Your address is added only if you ask for it.
- Nobody verifies who wrote a message. Do not trust links or requests in them.

## New: hidden BCN (beta)

- **Hidden BCN** in the menu: a second balance whose amounts and recipients are not visible on the blockchain. Deposit from the main balance, send to `hl1…` addresses, withdraw to any BCN address. Everything is computed in the program itself.
- The keys come from the same 24 words, so the phrase alone restores hidden coins, here and in Amethyst Web Wallet. Nothing new to back up.
- **This is a test stage with real coins.** A 2-of-3 federation holds the deposits, all its signers are run by one team, and there has been no independent audit. Keep only small amounts there. A deposit costs about 50 BCN, a hidden transfer about 52.5 BCN, a withdrawal about 10.5 BCN. Spending many coins at once costs more.
- The form shows what will arrive, every fee and the total while you type, and offers the largest possible amount if the balance is not enough.
- **To an ordinary BCN address too:** enter a `bcnZ…` address in the hidden send form and the layer pays it out there. The amount and the address of a withdrawal are public, and the amount is limited to 2 significant digits; only its source stays hidden. The wallet checks the address for typing errors.
- The wallet talks to the layer's node at `node.bytecoin.community`. It sees your IP address and finished transactions, not your keys, amounts or which coins are yours.
- Needs a wallet with 24 words (Amethyst). Old, Ledger and view-only wallets are not supported.

## New: Windows Hello

- Open a wallet with your face, fingerprint or the Windows PIN instead of the password, and confirm payments the same way if you like. The wallet offers it after you open a wallet with its password; you can change it in Settings → Behaviour.
- The password is stored on this PC encrypted; Windows gives the key only after you confirm. The password always works too. Anyone who knows your Windows PIN and can use your Windows account can open the wallet, get the stored password and, with it, the 24 words. If that is not acceptable, answer "Password only".

## Smaller changes

- New start screen: your wallets first, then the ways to create or restore one. The "⋯" menu opens the wallet's folder or removes the wallet from the list; the file stays on the disk.
- The language is chosen from one list instead of 20 buttons.
- The window keeps its size and sharpness on monitors with different scaling.
- The P2P page offers to download BCN P2P when it is not found.
- The remote node can be chosen on the start screen, before the first connection: automatic, a known node or your own.
- After changing the node, the program returns to Settings (it opened the P2P page).
- `BCNWallet.exe --testnet` works on the test network with test coins, its own settings and its own wallets.
- The program comes with `hlnative.dll`: the curve arithmetic of the hidden layer. Its source and build script are in `tools/hlnative`; the wallet loads it only if its SHA-256 is the expected one.
