# RePay Wallet Figma implementation verification

Figma design sections: AR mobile 311:2, AR desktop 311:605, EN mobile 302:2, EN desktop 303:2. 56 original frames rendered using the source layout and original bundled assets and Tajarib typeface. No simulated device frame/status clock.

- Tested 402×844 and 1440×900.
- 56 actual interactive preview states captured, as well as 56 isolated design-state screenshots.
- Functional browser tests passed in all four configurations.
- Preview only: no genuine card details, authentication or payments enabled by this front-end change.
- Pixel comparison excludes top 50px and outer mobile corner display artifacts. Changed pixels are those with a maximum RGB channel difference above 12; percentages below are not a subjective fidelity rating. Live preview labels and synthetic account data are intentional; remaining differences include browser font and vector antialiasing.

| Frame | Screen | Design state changed pixels | Actual preview changed pixels |
|---|---|---:|---:|
| arm-0 | Mobile number | 0.967% | 0.967% |
| arm-1 | Verification code | 1.323% | 1.323% |
| arm-2 | Add payment card | 2.321% | 2.322% |
| arm-3 | Payment approval | 2.694% | 2.694% |
| arm-4 | Profile | 2.127% | 2.177% |
| arm-5 | Avatar picker | 2.201% | 2.247% |
| arm-6 | Edit name | 1.858% | 1.903% |
| arm-7 | Edit email | 2.700% | 2.895% |
| arm-8 | Cards | 0.418% | 0.418% |
| arm-9 | Transactions | 1.408% | 1.623% |
| arm-10 | Sign out | 2.074% | 2.119% |
| arm-11 | Delete account | 2.033% | 2.078% |
| arm-12 | Delete card | 1.375% | 1.375% |
| arm-13 | Language | 1.837% | 1.882% |
| ard-0 | Mobile number | 0.239% | 0.253% |
| ard-1 | Verification code | 0.326% | 0.345% |
| ard-2 | Add payment card | 0.569% | 0.602% |
| ard-3 | Payment approval | 0.677% | 0.717% |
| ard-4 | Profile | 0.519% | 0.562% |
| ard-5 | Avatar picker | 0.566% | 0.611% |
| ard-6 | Edit name | 0.587% | 0.634% |
| ard-7 | Edit email | 0.793% | 0.890% |
| ard-8 | Cards | 0.102% | 0.108% |
| ard-9 | Transactions | 0.343% | 0.419% |
| ard-10 | Sign out | 0.688% | 0.740% |
| ard-11 | Delete account | 0.678% | 0.730% |
| ard-12 | Delete card | 0.338% | 0.357% |
| ard-13 | Language | 0.383% | 0.418% |
| enm-0 | Mobile number | 1.153% | 1.153% |
| enm-1 | Verification code | 1.580% | 1.580% |
| enm-2 | Add payment card | 2.727% | 2.727% |
| enm-3 | Payment approval | 3.331% | 3.331% |
| enm-4 | Profile | 2.261% | 2.235% |
| enm-5 | Avatar picker | 2.188% | 2.165% |
| enm-6 | Edit name | 2.174% | 2.150% |
| enm-7 | Edit email | 2.428% | 2.405% |
| enm-8 | Cards | 0.450% | 0.450% |
| enm-9 | Transactions | 1.932% | 2.201% |
| enm-10 | Sign out | 2.034% | 2.011% |
| enm-11 | Delete account | 2.337% | 2.314% |
| enm-12 | Delete card | 1.105% | 1.105% |
| enm-13 | Language | 2.217% | 2.194% |
| end-0 | Mobile number | 0.284% | 0.301% |
| end-1 | Verification code | 0.388% | 0.411% |
| end-2 | Add payment card | 0.682% | 0.722% |
| end-3 | Payment approval | 0.815% | 0.863% |
| end-4 | Profile | 0.551% | 0.577% |
| end-5 | Avatar picker | 0.570% | 0.597% |
| end-6 | Edit name | 0.647% | 0.680% |
| end-7 | Edit email | 0.710% | 0.745% |
| end-8 | Cards | 0.110% | 0.116% |
| end-9 | Transactions | 0.471% | 0.568% |
| end-10 | Sign out | 0.666% | 0.699% |
| end-11 | Delete account | 0.740% | 0.777% |
| end-12 | Delete card | 0.272% | 0.288% |
| end-13 | Language | 0.442% | 0.462% |

The temporary Pages frontend uses the same Figma templates and styling while the unified Tarout hosting migration is pending. Its existing legacy transfer route is unchanged.
